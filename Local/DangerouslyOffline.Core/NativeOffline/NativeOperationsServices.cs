using System.Globalization;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>The entered operation as the primary session's stage script sees it (slice 5): id, recorded start with its stages, deaths so far.</summary>
internal sealed record NativeOperationSite(uint OperationId,NativeOperationStartRecord Record,int Deaths)
{
    /// <summary>The recorded faction ids of the operation mapped onto the operation system's factions at RPC120 (empty: none mapped). The stage
    /// script maps the recorded literals of its events through it (the team setups and spawns carry the recorded primary and secondary ids).</summary>
    internal IReadOnlyDictionary<ulong,ulong> Factions{get;init;}=new Dictionary<ulong,ulong>();
    /// <summary>DockingBays grants at the extraction runner (<see cref="NativeOperationsServices.ExtractionMarket"/>) inside this operation.</summary>
    internal int Dockings{get;init;}
    /// <summary>The commander's credit balance when the operation was entered (the save is not written inside); null: unknown.</summary>
    internal long? Credits{get;init;}
    /// <summary>The paid crew members' shares when the operation was entered (the RPC114 balance is the start balance plus the reward after crew
    /// wages, <see cref="NativeOperationRewards.Net"/>).</summary>
    internal IReadOnlyList<decimal> CrewShares{get;init;}=[];
    /// <summary>The commander's merc coin balance when the operation was entered; null: unknown.</summary>
    internal long? MercCoins{get;init;}
    /// <summary>The merc coin weekly counter when the operation was entered (the RPC114 balance applies the caps, decision D64).</summary>
    internal NativeMercCoinWeek? MercCoinWeek{get;init;}
    /// <summary>The completion was sent (RPC114): records the reward (the recorded RPC114 JSON without the balance) to be paid at the return.</summary>
    internal Action<string>? Completed{get;init;}
}

/// <summary>
/// Operations (MIS-18; testing_tools/living-world/backend/OPERATIONS.md). Official capture full-20261101-072857 (shapes and counts only).
/// <list type="bullet">
/// <item>Slice 1, always on: the screen reads lobbies/list, lobbies/subscribe|unsubscribe, commander/info and available/details.</item>
/// <item>Slice 3, opt-in <see cref="OptInVariable"/>: one lobby per commander keyed by the client's wing id (lobbies/create, update, lock,
/// close), wing/info and wing/leave for a one-commander wing.</item>
/// <item>Slice 4, opt-in with a private <see cref="NativeOperationsPack"/>: the catalogue with the captured template records (RPC104/RPC103),
/// a solo start at a recorded site (RPC119 -> RPC105, commander/login gameMode=operation, RPC120 -> RPC108/110/107/109, active/start,
/// wing/info inside), the quit (RPC122 -> RPC111, wing/leave?insideOperation=1, login back).</item>
/// <item>Slice 5, opt-in with a pack whose start has recorded stages: <see cref="Site"/> feeds the primary session's stage script
/// (LocalScenarioAuthority: brief, transit, stage scenario, RPC108/110/113); RPC123 inside the operation is counted (the stage restarts) and
/// the quit answers RPC112 after a death (INFERRED), RPC111 otherwise.</item>
/// </list>
/// Lobby and operation state is in memory only (a lobby or an operation does not survive a server restart). The one durable effect is the
/// completion reward (<see cref="Complete"/>, <see cref="Rewards"/>, <see cref="NativeOperationRewards"/>): stored on the account at the
/// completion and paid into the save once the commander is out of the operation. Every write is logged without commander identity, so one
/// live attempt recovers the contract (event names <c>operations.*</c>).
/// Calls arrive from the HTTP dispatch (inside the store transaction) and from the replication sessions (UDP thread); one private lock
/// serializes them and nothing else is taken while it is held.
/// </summary>
internal sealed class NativeOperationsServices
{
    internal const string LobbyList="/2.0/elite/operations/lobbies/list",Subscribe="/2.0/elite/operations/lobbies/subscribe",
        Unsubscribe="/2.0/elite/operations/lobbies/unsubscribe",CommanderInfo="/2.0/elite/operations/commander/info",
        Details="/2.0/elite/operations/available/details",LobbyCreate="/2.0/elite/operations/lobbies/create",LobbyUpdate="/2.0/elite/operations/lobbies/update",
        LobbyLock="/2.0/elite/operations/lobbies/lock",LobbyClose="/2.0/elite/operations/lobbies/close",ActiveStart="/2.0/elite/operations/active/start",
        WingInfo="/2.0/elite/wing/info",WingLeave="/2.0/elite/wing/leave";
    /// <summary>Opt-in: "1"/"on"/"true" = the lobby slice (empty catalogue); the path of an <c>edo-operations/1</c> pack = lobby, catalogue and
    /// recorded starts. Absent or anything else: off (slice 1 and 2 only, the start routes answer 501 as before).</summary>
    internal const string OptInVariable="EDO_OPERATIONS";
    /// <summary>EVIDENCE: lobbies/list carried maximum 5000 in 4 of 4 replies.</summary>
    internal const int LobbyMaximum=5000;
    /// <summary>EVIDENCE (1 sample): commander/info firstcompletionbonus 0.25 for a commander with no completed operation.</summary>
    internal const double FirstCompletionBonus=0.25;
    /// <summary>EVIDENCE: the operation id was the low 32 bits of the client's wing id plus 26 in 2 of 2 solo starts (one id sequence,
    /// INFERRED). POLICY: offline ids follow the same rule, so they are deterministic per lobby (a retransmitted RPC119 gets the same id).</summary>
    internal const uint OperationIdOffset=26;
    /// <summary>POLICY: the RPC103 value of every offered system (the official value of the commander's own system at the screen open was 0.14;
    /// its meaning is UNKNOWN).</summary>
    internal static readonly uint SystemValue=BitConverter.SingleToUInt32Bits(0.14f);
    /// <summary>The primary server id of the local directory document (OfflineWorldAuthority.DirectoryDocument).</summary>
    internal const int LocalServerId=1;
    /// <summary>The 32 template keys of the captured available/details reply (game identifiers), in captured order.</summary>
    internal static readonly string[] Templates=
    [
        "operation_counterattack","operation_extremecz","operation_burningrescue","operation_megashipmassacrereclaim",
        "operation_megashipmassacrestrike","operation_surfacerescue","operation_counterattack_easy","operation_counterattack_powerplay",
        "operation_counterattack_powerplay_easy","operation_extremecz_easy","operation_extremecz_powerplay","operation_extremecz_powerplay_easy",
        "operation_burningrescue_easy","operation_burningrescue_powerplay","operation_burningrescue_powerplay_easy",
        "operation_megashipmassacrereclaim_easy","operation_megashipmassacrereclaim_powerplay","operation_megashipmassacrereclaim_powerplay_easy",
        "operation_megashipmassacrestrike_easy","operation_megashipmassacrestrike_powerplay","operation_megashipmassacrestrike_powerplay_easy",
        "operation_surfacerescue_easy","operation_surfacerescue_powerplay","operation_surfacerescue_powerplay_easy",
        "operation_blockadeclearance","operation_blockadeclearance_easy","operation_blockadeclearance_powerplay",
        "operation_blockadeclearance_powerplay_easy","operation_priority_data_recovery","operation_priority_data_recovery_easy",
        "operation_priority_data_recovery_powerplay","operation_priority_data_recovery_powerplay_easy",
    ];
    /// <summary>Members of each available/details entry, captured order (all strings).</summary>
    internal static readonly string[] DetailMembers=["name","description","objectives","requiredequipment"];
    private static readonly HashSet<string> TemplateSet=new(Templates,StringComparer.Ordinal);

    private enum Phase{Started,LoggedIn,Inside}
    private sealed record Lobby(string Template,ulong System,bool Powerplay,ulong WingId,bool InviteOnly,long Created,bool Locked);
    private sealed record Operation(uint Id,ulong WingId,string Template,ulong System,NativeOperationStartRecord Record,Phase Phase)
    {
        /// <summary>RPC123 notices received while the commander was in this operation (slice 5).</summary>
        internal int Deaths{get;init;}
        /// <summary>The operation system's served factions, read once at the operation login (HTTP dispatch; null = no document).</summary>
        internal IReadOnlyList<StarsystemFaction>? LocalFactions{get;init;}
        /// <summary>The faction map applied to RPC107 at RPC120 (recorded id -> served id).</summary>
        internal IReadOnlyDictionary<ulong,ulong> FactionMap{get;init;}=new Dictionary<ulong,ulong>();
        /// <summary>DockingBays grants at the extraction runner inside this operation (slice 6c).</summary>
        internal int Dockings{get;init;}
        /// <summary>The commander's balance at active/start (the RPC114 reward's "credits").</summary>
        internal long? Credits{get;init;}
        /// <summary>The paid crew shares and the merc coin balance at active/start (the RPC114 "credits" and "mercCoins").</summary>
        internal IReadOnlyList<decimal> CrewShares{get;init;}=[];
        internal long? MercCoins{get;init;}
        internal NativeMercCoinWeek? MercCoinWeek{get;init;}
        /// <summary>The completion reward of this operation was recorded (one per operation).</summary>
        internal bool Rewarded{get;init;}
    }
    /// <summary>The extraction runner's market id (EVIDENCE: run 1 of full-20261113-023323, the end docking "Frontline Runner" at 127000512, the
    /// RunnerJumpIns site of RPC107 in 3 templates).</summary>
    internal const ulong ExtractionMarket=127000512;
    /// <summary>
    /// A DockingBays grant was committed (World.Docking.Granted): one at the extraction runner inside an operation counts as the extraction
    /// dock the chain's completion waits for (EVIDENCE 1 of 1: the client's DockingBays claim names owner 127000512 and the official completion came 14.4 s after it,
    /// as the last wing member docked). Must not block.
    /// </summary>
    internal void Granted(ulong market)
    {
        if(market!=ExtractionMarket)return;
        lock(gate)
        {
            if(operation is not {Phase:Phase.LoggedIn or Phase.Inside} active)return;
            operation=active with{Dockings=active.Dockings+1};
            Log("info","operations.extraction.docking","Docking granted at the extraction runner.",operation);
        }
    }

    private readonly object gate=new();
    private readonly Func<long> clock;
    private Lobby? lobby;
    private Operation? operation;
    // The operation that ended last (id, deaths): the quit's wing/leave ends the operation before its RPC122 arrives (2 of 2), and the RPC122
    // reply depends on whether the commander died in it.
    private (uint Id,int Deaths)? ended;
    // The last completion reward until a transaction finds it on the account (Complete, Rewards).
    private NativeOperationReward? completed;

    internal NativeOperationsServices(Func<long> unixNow){clock=unixNow;}
    /// <summary>The lobby and start slices (opt-in; tests set it directly).</summary>
    internal bool Enabled{get;set;}
    /// <summary>The private pack (catalogue templates and recorded starts); null = the lobby slice only.</summary>
    internal NativeOperationsPack? Pack{get;set;}
    /// <summary>The client's run id (OfflineGameData.RunId, the runID of its HTTP calls): the member run id of RPC109.</summary>
    internal ulong ClientRunId{get;set;}
    // The commander of the last served operations route (commander id, plain name): the RPC109 member (the UDP thread has no account).
    private (uint Id,string Name)? member;
    /// <summary>
    /// The minor factions of a system's served starsystem document (OfflineGameData: the starsystem catalog; null = no document). RPC107's faction
    /// parameters are mapped onto them (<see cref="MapFactions"/>). Called outside the private lock.
    /// </summary>
    internal Func<ulong,IReadOnlyList<StarsystemFaction>?>? Factions{get;set;}
    /// <summary>The RPC109 member identity (set by every served operations route; tests set it directly).</summary>
    internal (uint Id,string Name)? MemberIdentity{get{lock(gate)return member;}set{lock(gate)member=value;}}

    /// <summary>Reads <see cref="OptInVariable"/>: off unless "1"/"on"/"true" or a pack path. A pack that fails to load leaves the lobby slice on.</summary>
    internal static NativeOperationsServices FromEnvironment(Func<long> unixNow,bool sharedMode)
    {
        var services=new NativeOperationsServices(unixNow);
        var value=Environment.GetEnvironmentVariable(OptInVariable)?.Trim();
        if(string.IsNullOrEmpty(value)||sharedMode)return services;
        if(value.ToLowerInvariant() is "1" or "on" or "true")services.Enabled=true;
        else if(Path.IsPathFullyQualified(value))
        {
            services.Enabled=true;
            try{services.Pack=NativeOperationsPack.Load(value);}
            // Any refusal of the deploy-supplied pack (I/O, JSON kinds, codec bounds) leaves the lobby slice on; it never stops the server.
            catch(Exception error)when(error is not(OutOfMemoryException or StackOverflowException))
            {OfflineDiagnostics.Current?.Write("error","business.operations","operations.pack.invalid","The Operations pack was refused; only the lobby slice is served.",exception:error);}
        }
        else return services;
        OfflineDiagnostics.Current?.Write("info","business.operations","operations.optin.on","Operations lobbies are on (EDO_OPERATIONS).",
            new Dictionary<string,string?>{["pack"]=services.Pack?.Describe()??"none"});
        return services;
    }

    /// <summary>The operation system while the commander is logged into an operation (the session's selected system follows it); else null.</summary>
    internal ulong? SiteSystem{get{lock(gate)return operation is {Phase:Phase.LoggedIn or Phase.Inside} active?active.System:null;}}
    /// <summary>
    /// The entered operation for the primary session's stage script (LocalScenarioAuthority, slice 5): its id, its recorded start (with the
    /// recorded stages) and the deaths counted so far; null when the commander is not logged into an operation or the pack has no stages for it.
    /// </summary>
    internal NativeOperationSite? Site
    {
        get{lock(gate)return operation is {Phase:Phase.LoggedIn or Phase.Inside,Record.Stages:not null} active
            ?new(active.Id,active.Record,active.Deaths){Factions=active.FactionMap,Dockings=active.Dockings,Credits=active.Credits,
                CrewShares=active.CrewShares,MercCoins=active.MercCoins,MercCoinWeek=active.MercCoinWeek,Completed=reward=>Complete(active.Id,reward)}:null;}
    }

    /// <summary>
    /// The completion of an entered operation (LocalScenarioAuthority, after its RPC114; session thread): the reward is kept here and handed to
    /// <see cref="CompletionRecorded"/> (the host stores it on the account at once when the store is free) and to every later
    /// <see cref="Rewards"/> call. One reward per operation; a completion of another or no operation is ignored. EVIDENCE (1 of 1): the official
    /// RPC114 carried the new balance, and the first savegame read after the return held the reward (credits net of crew wages, merc coins,
    /// the ship-locker items).
    /// </summary>
    internal void Complete(uint operationId,string reward)
    {
        lock(gate)
        {
            if(operation is not {Phase:Phase.LoggedIn or Phase.Inside} active||active.Id!=operationId)
            {Log("warning","operations.reward.unknown","A completion for an operation that is not entered; no reward.",operation);return;}
            if(active.Rewarded){Log("warning","operations.reward.repeated","A second completion of the same operation; no second reward.",active);return;}
            operation=active with{Rewarded=true};
            completed=new NativeOperationReward{Token=Wire.Id(),OperationId=operationId,Template=active.Template,Reward=reward,CompletedUnix=clock()};
            Log("info","operations.reward.pending","Operation completed; the reward is paid when the commander is back in the main game.",active);
        }
        try{CompletionRecorded?.Invoke();}
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","business.operations","operations.reward.store.failed","The completion reward could not be stored now; the next data call stores it.",exception:error);}
    }
    /// <summary>Called after <see cref="Complete"/> kept a reward, outside the private lock (the host: a bounded store update that calls
    /// <see cref="Rewards"/>). Must not block for long.</summary>
    internal Action? CompletionRecorded{get;set;}
    /// <summary>
    /// Inside a store transaction for <paramref name="account"/> (every data call, and the completion's own update): stores the completion
    /// reward kept here on the account (once, by its token), and pays the account's stored rewards when the commander is out of the operation
    /// (not logged into one, or this call is the login back, <paramref name="leaving"/>). POLICY: a completed operation pays even when the
    /// commander died or quit after the completion (RPC114 already showed the reward).
    /// </summary>
    internal void Rewards(AccountState account,bool leaving)
    {
        NativeOperationReward? kept;bool inside;
        lock(gate){kept=completed;inside=operation is {Phase:Phase.LoggedIn or Phase.Inside};}
        // A token already on the loaded account was committed by an earlier transaction: the copy kept here is no longer needed.
        if(kept is not null&&!NativeOperationRewards.Store(account,kept))lock(gate)if(ReferenceEquals(completed,kept))completed=null;
        if(!inside||leaving)NativeOperationRewards.Pay(account);
    }
    private void End(){ended=(operation!.Id,operation.Deaths);operation=null;}

    /// <summary>True when commander/login?gameMode=operation may log in: the opt-in is on and an RPC119 start was served.</summary>
    internal bool CanEnter{get{lock(gate)return Enabled&&operation is not null;}}
    /// <summary>
    /// commander/login (called once the login is committed): true when <paramref name="gameMode"/> may log in. "operation" needs the opt-in and an operation started by RPC119
    /// (it then counts as entered). Any other mode ends a started operation and drops the lobby (EVIDENCE: the quit logs in with the previous
    /// mode; POLICY: a relog leaves the wing). Non-operation modes are not decided here.
    /// </summary>
    internal bool Login(string gameMode)
    {
        uint entered;ulong system;
        lock(gate)
        {
            if(gameMode=="operation")
            {
                if(!Enabled||operation is null){Log("warning","operations.login.refused","Operation login without a started operation.",null);return false;}
                operation=operation with{Phase=operation.Phase==Phase.Inside?Phase.Inside:Phase.LoggedIn};
                Log("info","operations.login","Commander logged into the operation.",operation);
                (entered,system)=(operation.Id,operation.System);
            }
            else
            {
                if(operation is not null){Log("info","operations.ended.login","A non-operation login ended the operation.",operation);End();}
                lobby=null;return true;
            }
        }
        // The operation system's factions for RPC107 (fix a): read here, on the HTTP dispatch like every other starsystem document read, and
        // outside the private lock; RPC120 (replication thread) only reads the stored list.
        var local=SystemFactions(system);
        lock(gate)if(operation?.Id==entered)operation=operation with{LocalFactions=local};
        return true;
    }
    /// <summary>POLICY (protect the save): no savegame write is accepted while logged into an operation (EVIDENCE: the client sent none).</summary>
    internal bool RefusesSave{get{lock(gate)return operation is {Phase:Phase.LoggedIn or Phase.Inside};}}

    internal NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(path is LobbyList or Subscribe or Unsubscribe or CommanderInfo or Details)return ScreenRead(account,method,path,query,body);
        if(!Enabled||path is not(LobbyCreate or LobbyUpdate or LobbyLock or LobbyClose or ActiveStart or WingInfo or WingLeave))return null;
        NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        if(path!=WingLeave)NativeProfileData.Field(query,"cmdrId");
        lock(gate)
        {
            member=(account.NativeUserId,CommanderName(account));
            switch(path)
            {
                case LobbyCreate:
                {
                    NativeProfileData.Verb(method,"PUT");
                    var created=new Lobby(Template(query),Unsigned(query,"systemAddress"),Flag(query,"powerplay"),Unsigned(query,"wingId"),false,clock(),false);
                    lobby=created;Log("info","operations.lobby.created","Lobby created.",null,created);
                    return new(200,"{}");
                }
                case LobbyUpdate:
                {
                    NativeProfileData.Verb(method,"PUT");
                    var wing=Unsigned(query,"wingId");var current=Own(wing);
                    lobby=current with{Template=Template(query),System=Unsigned(query,"systemAddress"),Powerplay=Flag(query,"powerplay"),InviteOnly=Flag(query,"inviteOnly")};
                    Log("info","operations.lobby.updated","Lobby updated.",null,lobby);
                    return new(200,"{}");
                }
                case LobbyLock:
                {
                    NativeProfileData.Verb(method,"PUT");
                    var current=Own(Unsigned(query,"wingId"));var unlock=Flag(query,"unlock");
                    if(!unlock&&Pack?.Start(current.Template,current.System) is null)
                    {
                        // POLICY: only a recorded site can start (the RPC105/RPC107 site data is replayed, not generated). Refusing the lock keeps
                        // the client out of the start request, which would otherwise go unanswered.
                        Log("warning","operations.lock.unrecorded","No recorded site for this template and system; the start is refused.",null,current);
                        throw new NativeDataException(409,"No recorded operation site for this template and system.");
                    }
                    lobby=current with{Locked=!unlock};Log("info","operations.lobby.locked",unlock?"Lobby unlocked.":"Lobby locked for the start.",null,lobby);
                    return new(204,"");
                }
                case LobbyClose:
                {
                    NativeProfileData.Verb(method,"PUT");
                    var wing=Unsigned(query,"wingId");var start=Flag(query,"operationStart");
                    if(lobby?.WingId==wing)lobby=null;
                    else Log("warning","operations.lobby.close.unknown","Close for a wing without a lobby; answered as captured.",null);
                    if(start&&operation?.WingId!=wing)Log("warning","operations.close.nostart","Close with operationStart=1 but no started operation.",null);
                    Log("info","operations.lobby.closed",start?"Lobby closed for the start.":"Lobby abandoned.",operation);
                    return new(200,"{}");
                }
                case ActiveStart:
                {
                    NativeProfileData.Verb(method,"PUT");
                    if(!query.TryGetValue("insideOperation",out var inside)||inside!="1")throw new NativeDataException(400,"active/start needs insideOperation=1.");
                    if(!uint.TryParse(NativeProfileData.Field(query,"operationId"),NumberStyles.None,CultureInfo.InvariantCulture,out var id))
                        throw new NativeDataException(400,"Invalid native field: operationId");
                    if(operation is not {Phase:Phase.LoggedIn or Phase.Inside} active||active.Id!=id)
                    {Log("warning","operations.active.unknown","active/start for an operation that is not entered.",operation);throw new NativeDataException(404,"No entered operation with this id.");}
                    operation=active with{Phase=Phase.Inside,Credits=account.Commander.Credits,MercCoins=account.NativeSave?.MercCoins,MercCoinWeek=account.NativeSave?.MercCoinWeek,
                        CrewShares=account.NativeProfile.Crew.Where(member=>member.Paid).Select(member=>member.Wages).ToArray()};
                    Log("info","operations.active.start","The commander is inside the operation.",operation);
                    var now=clock();
                    return new(200,new JsonObject
                    {
                        ["operation"]=new JsonObject{["id"]=active.Id,["wingId"]=active.WingId,["status"]=0,["templateName"]=active.Template,
                            ["templateVersion"]=LocalReplicationApplication.OperationsTemplateVersion,["system"]=active.System,["serverId"]=LocalServerId},
                        ["wing_data"]=new JsonObject{["ts"]=now,["wingId"]=active.WingId,["commanders"]=new JsonArray(Member(account,query,now),null,null,null),
                            ["leaderId"]=(ulong)account.NativeUserId},
                    }.ToJsonString());
                }
                case WingInfo:
                {
                    NativeProfileData.Verb(method,"GET");
                    var inside=query.TryGetValue("insideOperation",out var flag)&&flag=="1";
                    if(query.ContainsKey("insideOperation")&&!inside)throw new NativeDataException(400,"Invalid native field: insideOperation");
                    // The operation's wing from the served start on (the lobby is closed before the operation login).
                    if(operation is {} active)return new(200,WingDocument(account,query,active.WingId,null));
                    if(lobby is {} current)return new(200,WingDocument(account,query,current.WingId,current));
                    // UNKNOWN: the official reply without a wing was never captured (the client asked only inside a wing).
                    Log("warning","operations.wing.none","wing/info without a lobby or an operation.",null);
                    throw new NativeDataException(404,"No local wing.");
                }
                default:
                {
                    // wing/leave: no cmdrId (EVIDENCE, 6 of 6); 200 {"result":"OK"}. insideOperation=1 is the quit (2 of 2): the operation ends.
                    NativeProfileData.Verb(method,"PUT");
                    if(query.TryGetValue("insideOperation",out var inside)&&inside!="1")throw new NativeDataException(400,"Invalid native field: insideOperation");
                    if(inside=="1")
                    {
                        if(operation is not null){Log("info","operations.ended.quit","The commander left the operation.",operation);End();}
                    }
                    else if(lobby is not null){Log("info","operations.lobby.left","The commander left the lobby wing.",null,lobby);lobby=null;}
                    return new(200,"{\"result\":\"OK\"}");
                }
            }
        }
    }

    /// <summary>
    /// The native calls (LocalReplicationApplication): RPC117/RPC118 (catalogue, needs the pack), RPC119 (start, missions role), RPC120 and
    /// RPC122 (operation session, primary role). Null = not answered here.
    /// </summary>
    internal NativeMissionReply[]? HandleNative(NativeMissionCall call,bool missionsRole)
    {
        if(!Enabled)return null;
        switch(call.Method)
        {
            case EdServerOperationsCatalogueCodec.CatalogueRequestMethod when missionsRole&&Pack is {} pack:
            {
                var (request,_)=EdServerOperationsCatalogueCodec.ReadCatalogueRequest(call.Payload,call.PayloadBits);
                return [Reply(EdServerOperationsCatalogueCodec.WriteReply(EdServerOperationsCatalogueCodec.CatalogueReplyMethod,request,
                    new(LocalReplicationApplication.OperationsTemplateVersion,ValidUntil(),0,LocalReplicationApplication.OperationsRange,[],pack.Templates)))];
            }
            case EdServerOperationsCatalogueCodec.SystemRequestMethod when missionsRole&&Pack is {} pack:
            {
                var query=EdServerOperationsCatalogueCodec.ReadSystemRequest(call.Payload,call.PayloadBits);
                // POLICY: a template with a recorded start offers its recorded sites; any other template the requested system (the lobby can be
                // built and abandoned there; its lock is refused). Every offered system is listed once with SystemValue.
                var templates=pack.Templates.Select(template=>template with{Systems=pack.Sites(template.Name.ToString()) is {Count:>0} sites?sites:[query.System]}).ToArray();
                var systems=templates.SelectMany(template=>template.Systems).Distinct().Select(system=>(system,SystemValue)).ToArray();
                Log("debug","operations.catalogue","System catalogue RPC117 answered from the pack.",null,null,
                    ("systems",systems.Length.ToString(CultureInfo.InvariantCulture)));
                return [Reply(EdServerOperationsCatalogueCodec.WriteReply(EdServerOperationsCatalogueCodec.SystemReplyMethod,query.Request,
                    new(LocalReplicationApplication.OperationsTemplateVersion,ValidUntil(),query.System,LocalReplicationApplication.OperationsRange,systems,templates)))];
            }
            case EdServerOperationsStartCodec.StartRequestMethod when missionsRole:
            {
                var request=EdServerOperationsStartCodec.ReadStartRequest(call.Payload,call.PayloadBits);
                var template=request.Template.ToString();
                lock(gate)
                {
                    if(Pack?.Start(template,request.System) is not {} record)
                    {
                        Log("warning","operations.start.unrecorded","RPC119 for a template and system without a recorded site; not answered.",null,null,
                            ("template",template),("system",request.System.ToString(CultureInfo.InvariantCulture)));
                        return null;
                    }
                    if(request.Version!=record.Start.Version)
                        Log("warning","operations.start.version","RPC119 names another template version than the recorded start.",null,null,
                            ("version",request.Version.ToString(CultureInfo.InvariantCulture)));
                    var id=unchecked((uint)request.WingId+OperationIdOffset);
                    // A retransmitted or repeated RPC119 for the same operation keeps its phase (an entered operation stays entered).
                    if(operation is not {} same||same.Id!=id||same.WingId!=request.WingId||same.Template!=template||same.System!=record.System)
                        operation=new(id,request.WingId,template,record.System,record,Phase.Started);
                    Log("info","operations.start","RPC119 answered with the recorded RPC105.",operation,null,("flag",request.Flag.ToString(CultureInfo.InvariantCulture)));
                    // A start derived from a joined capture (operations_pack.py, slice 6a) carries system key 0: the capture had no RPC105, so the
                    // official key is not known from it. The served key is the one this server uses for that system (NativeSystemKeys).
                    var systems=record.Start.Systems.Select(entry=>entry.Key==0?entry with{Key=NativeSystemKeys.For(entry.System)}:entry).ToArray();
                    if(record.Start.Systems.Any(entry=>entry.Key==0))
                        Log(NativeSystemKeys.HasKey(record.System)?"info":"warning","operations.start.key",
                            NativeSystemKeys.FromClientPack(record.System)?"Derived start: the client-pack system key of the site is served (tree unproven until EDO_SYSTEM_KEYS_PACK_TRUSTED)."
                            :NativeSystemKeys.HasKey(record.System)?"Derived start: the official system key of the site is served."
                                :"Derived start: no official system key for the site (EDO_SYSTEM_KEYS); the fallback key is served and the client may not find the runner's body.",
                            operation,null,("official",NativeSystemKeys.HasKey(record.System).ToString()),
                            ("clientPack",NativeSystemKeys.FromClientPack(record.System).ToString()));
                    return [Reply(EdServerOperationsStartCodec.WriteStart(record.Start with{Request=request.Request,OperationId=id,Systems=systems}))];
                }
            }
            case EdServerOperationsStartCodec.DataRequestMethod when !missionsRole:
            {
                var (id,value,flag)=EdServerOperationsStartCodec.ReadDataRequest(call.Payload,call.PayloadBits);
                lock(gate)
                {
                    if(operation is not {} active||active.Id!=id)
                    {
                        Log("warning","operations.data.unknown","RPC120 for an operation that was not started; not answered.",operation);
                        return null;
                    }
                    if(member is not {} me)
                    {Log("warning","operations.data.nomember","RPC120 before any operations route named the commander; not answered.",active);return null;}
                    // EVIDENCE (3 of 3): the official replies came in one tick in this order (108, 110, 107, 109); the U32 and U8 of RPC120 are
                    // logged (meaning UNKNOWN). RPC109 is the one-member wing of this commander (run id, commander id, user id = commander id
                    // offline, plain name).
                    Log("info","operations.data","RPC120 answered with the recorded RPC108/110/107 and the local RPC109.",active,null,
                        ("value",value.ToString("X8",CultureInfo.InvariantCulture)),("flag",flag.ToString(CultureInfo.InvariantCulture)));
                    var name=System.Text.Encoding.UTF8.GetBytes(me.Name);
                    if(name.Length>EdServerOperationsStartCodec.MaximumNameBytes)throw new InvalidDataException("The commander name exceeds the member bound.");
                    var map=new Dictionary<ulong,ulong>();
                    NativeMissionReply[] replies=[..active.Record.Data.Select(reply=>new NativeMissionReply(reply.PayloadBits,
                        LocalFactions(EdServerOperationsStartCodec.Readdress(reply.Payload,reply.PayloadBits,id),reply.PayloadBits,active,active.LocalFactions,map))),
                        Reply(EdServerOperationsStartCodec.WriteMembers(id,[new(ClientRunId&0xFFFF_FFFF_FFFFUL,me.Id,me.Id,new EdServerMissionText(name))]))];
                    // The stage script maps the same recorded ids in its events (team setups, spawns).
                    operation=active with{FactionMap=map.Where(pair=>pair.Key!=pair.Value).ToDictionary(pair=>pair.Key,pair=>pair.Value)};
                    return replies;
                }
            }
            case EdServerOperationsStartCodec.QuitRequestMethod when !missionsRole:
            {
                var id=EdServerOperationsStartCodec.ReadQuitRequest(call.Payload,call.PayloadBits);
                bool afterDeath;
                lock(gate)
                {
                    // POLICY: the quit is always acknowledged, so a commander is never held in an operation. INFERRED (1 + 1 samples): RPC111 after
                    // the run without a death, RPC112 after the run with one; the operation (or the one that just ended by wing/leave, which came
                    // first in 2 of 2) decides which. The operation ends with wing/leave or the next login.
                    var deaths=operation?.Id==id?operation.Deaths:ended?.Id==id?ended.Value.Deaths:0;
                    afterDeath=deaths>0;
                    Log("info","operations.quit",afterDeath?"RPC122 answered with RPC112 (a death in this operation).":"RPC122 answered with RPC111.",operation,null,
                        ("known",(operation?.Id==id||ended?.Id==id).ToString()),("deaths",deaths.ToString(CultureInfo.InvariantCulture)));
                }
                return [Reply(EdServerOperationsStartCodec.WriteQuitReply(id,afterDeath))];
            }
            case EdServerDeathSequenceCodec.OperationsNoticeMethod when missionsRole:
            {
                // RPC123 (the destruction notice), delivered by LocalReplicationApplication once its group committed (its RPC102 reply stays with
                // the session; null is returned). Inside an operation it is counted: the stage script stops the live stage scenario (EVIDENCE
                // 1 of 1) and the quit answers RPC112.
                lock(gate)
                {
                    if(operation is {Phase:Phase.LoggedIn or Phase.Inside} active)
                    {
                        operation=active with{Deaths=active.Deaths+1};
                        Log("info","operations.death","Death inside the operation; the stage scenario stops and restarts on the next island.",operation);
                    }
                }
                return null;
            }
            default:return null;
        }
    }

    private IReadOnlyList<StarsystemFaction>? SystemFactions(ulong system)
    {
        try{return Factions?.Invoke(system);}
        catch(Exception error) when(error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Log("warning","operations.data.factions.unavailable","The operation system's factions could not be read; RPC107 keeps the recorded factions.",null,null,
                ("system",system.ToString(CultureInfo.InvariantCulture)),("error",error.GetType().Name));
            return null;
        }
    }

    /// <summary>
    /// RPC107 with its faction parameters (PrimaryFactionID, SecondaryFactionID of every stage) mapped onto the factions the client has for the
    /// operation system; other replies unchanged. EVIDENCE: the client looks the primary faction up in the operation system's document; our
    /// faction ids are minted locally (FactionIdPolicy), so the recorded official id was missing there and the client logged
    /// "SD: No MF '&lt;system&gt;'" at the operation load (owner run, 2026-11-13; absent in both official netLogs), after which the operation sites
    /// did not appear (objective without a place name, no target, the drop at the megaship's position found no dock).
    /// </summary>
    private static byte[] LocalFactions(byte[] payload,int bits,Operation active,IReadOnlyList<StarsystemFaction>? local,Dictionary<ulong,ulong> collect)
    {
        if(payload[0]!=EdServerOperationsStartCodec.DataReplyMethod)return payload;
        var found=EdServerOperationsStartCodec.FindFactionParameters(payload,bits);
        // Site owner factions (the megaship, the target site) carry the same ids as the named parameters (3 templates); a site whose owner is
        // not a named stage faction (the runners' fixed owner) is left alone.
        var map=MapFactions(found.Where(item=>item.Name!=EdServerOperationsStartCodec.SiteFaction).Select(item=>(item.Name,item.Faction)).ToArray(),local);
        foreach(var (from,to) in map)collect[from]=to;
        var replaced=found.Where(item=>map.TryGetValue(item.Faction,out var to)&&to!=item.Faction).Select(item=>(item.Bit,map[item.Faction])).ToArray();
        Log(local is null?"warning":"info","operations.data.factions",
            local is null?"No starsystem document for the operation system; RPC107 keeps the recorded factions."
                :"RPC107 faction parameters mapped onto the operation system's factions.",active,null,
            ("parameters",found.Count.ToString(CultureInfo.InvariantCulture)),("replaced",replaced.Length.ToString(CultureInfo.InvariantCulture)),
            ("localFactions",(local?.Count??0).ToString(CultureInfo.InvariantCulture)));
        return replaced.Length==0?payload:EdServerOperationsStartCodec.ReplaceValues(payload,bits,replaced);
    }

    /// <summary>
    /// Recorded faction id -> the id served in its place. EVIDENCE (3 official starts, 3 templates checked against the operation system's
    /// starsystem reply): PrimaryFactionID was the system's controlling faction (3 of 3) and SecondaryFactionID another faction listed in that
    /// system (2 of 2 checked: not the controller). POLICY: a recorded id that the local document lists is kept; otherwise a primary becomes the
    /// local controller and a secondary the most influential other visible faction (else the controller). Without a document nothing changes.
    /// </summary>
    internal static IReadOnlyDictionary<ulong,ulong> MapFactions(IReadOnlyList<(string Name,ulong Faction)> recorded,IReadOnlyList<StarsystemFaction>? local)
    {
        var map=new Dictionary<ulong,ulong>();
        if(local is null||local.Count==0)return map;
        var listed=local.Select(faction=>faction.Id).ToHashSet();
        var visible=local.Where(faction=>!faction.Hidden&&faction.Name!="FleetCarrier").ToArray();
        var controller=visible.FirstOrDefault(faction=>faction.Controller)??visible.OrderByDescending(faction=>faction.Influence).FirstOrDefault();
        if(controller is null)return map;
        var other=visible.Where(faction=>faction.Id!=controller.Id).OrderByDescending(faction=>faction.Influence).ThenBy(faction=>faction.Id).FirstOrDefault()??controller;
        foreach(var (name,faction) in recorded)
        {
            if(map.ContainsKey(faction))continue;
            map[faction]=listed.Contains(faction)?faction:name=="PrimaryFactionID"?controller.Id:other.Id;
        }
        return map;
    }

    private NativeDataReply ScreenRead(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        NativeProfileData.Field(query,"cmdrId");NativeProfileData.OwnCommander(account,query);NativeProfileData.NoBody(body);
        switch(path)
        {
            case LobbyList:
                // POLICY: no other commander exists offline, so no lobby of another player is listed; maximum as captured.
                NativeProfileData.Verb(method,"GET");
                return new(200,new JsonObject{["availableLobbies"]=new JsonArray(),["maximum"]=LobbyMaximum}.ToJsonString());
            case Subscribe:
            case Unsubscribe:
                // EVIDENCE: 200 {} (4 of 4 each). No lobby update exists offline to deliver, so no subscription is kept.
                NativeProfileData.Verb(method,"PUT");
                return new(200,"{}");
            case CommanderInfo:
                // POLICY: operationscompleted stays empty (no operation can be completed offline; its element shape was never captured).
                NativeProfileData.Verb(method,"GET");
                return new(200,new JsonObject{["firstcompletionbonus"]=FirstCompletionBonus,["operationscompleted"]=new JsonArray()}.ToJsonString());
            default:
            {
                // The captured template keys and members. POLICY: without a pack the server-localised texts are empty strings; with a pack that
                // carries the captured texts (one language, as captured) they are served for every language.
                NativeProfileData.Verb(method,"GET");
                var language=NativeProfileData.Field(query,"language");
                if(language.Length is 0 or >16||language.Any(c=>!char.IsAsciiLetter(c)&&c is not('-' or '_')))
                    throw new NativeDataException(400,"Invalid native token: language");
                var texts=Enabled?Pack?.Details:null;
                var reply=new JsonObject();
                foreach(var template in Templates)
                {
                    var entry=new JsonObject();
                    for(var i=0;i<DetailMembers.Length;i++)entry[DetailMembers[i]]=texts is not null&&texts.TryGetValue(template,out var values)?values[i]:"";
                    reply[template]=entry;
                }
                return new(200,reply.ToJsonString());
            }
        }
    }

    private Lobby Own(ulong wing)
    {
        if(lobby is not {} current||current.WingId!=wing)
        {Log("warning","operations.lobby.unknown","Lobby call for a wing without a lobby.",null);throw new NativeDataException(404,"No lobby for this wing.");}
        return current;
    }
    private static string Template(IReadOnlyDictionary<string,string> query)
    {
        var name=NativeProfileData.Field(query,"templateName");
        return TemplateSet.Contains(name)?name:throw new NativeDataException(400,"Unknown operation template.");
    }
    private static ulong Unsigned(IReadOnlyDictionary<string,string> query,string field)
        =>ulong.TryParse(NativeProfileData.Field(query,field),NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value!=0
            ?value:throw new NativeDataException(400,"Invalid native field: "+field);
    private static bool Flag(IReadOnlyDictionary<string,string> query,string field)=>NativeProfileData.Field(query,field) switch
    {"0"=>false,"1"=>true,_=>throw new NativeDataException(400,"Invalid native field: "+field)};
    private static ulong ValidUntil()=>(ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds()+3600;
    private static NativeMissionReply Reply(EdServerMissionWire wire){using(wire)return new(wire.PayloadBits,wire.CopyPayload());}

    private static string CommanderName(AccountState account)=>string.IsNullOrEmpty(account.Commander.Name)?account.DisplayName:account.Commander.Name;
    /// <summary>EVIDENCE: the wing member name is the lower-case hex of the UTF-8 name (wing_data and wing/info, 4 of 4 checked).</summary>
    private static string HexName(AccountState account)=>Convert.ToHexStringLower(System.Text.Encoding.UTF8.GetBytes(CommanderName(account)));
    /// <summary>
    /// The member's session block. POLICY: the official values (an 8-digit "to", the machine id, the last ping time, the server id, run ids and
    /// the peer connection details) describe the peer-to-peer wing session; offline the only member is this client, so it gets its own
    /// machine id (the request's machineId when it is a hex token), the local server id and empty/zero values for the rest (meaning UNKNOWN).
    /// </summary>
    private static (string To,string Machine,string Ping,string Server,string SessionRun,string ServerRun,string Connection) Session(IReadOnlyDictionary<string,string> query,long now)
    {
        var machine=query.TryGetValue("machineId",out var value)&&value.Length is >0 and <=32&&value.All(char.IsAsciiHexDigit)?value:"";
        return ("0",machine,DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture),
            LocalServerId.ToString(CultureInfo.InvariantCulture),"0","0","");
    }
    private static JsonObject Member(AccountState account,IReadOnlyDictionary<string,string> query,long now)
    {
        var s=Session(query,now);
        return new JsonObject{["id"]=(ulong)account.NativeUserId,["user_id"]=(ulong)account.NativeUserId,["name"]=HexName(account),["leader"]=true,
            ["xuid"]=null,["onlineId"]=null,["accountId"]=null,["session"]=new JsonObject{["to"]=s.To,["machine_id"]=s.Machine,["lastPingTime"]=s.Ping,
                ["server_id"]=s.Server,["session_runid"]=s.SessionRun,["server_runid"]=s.ServerRun,["connectionDetails"]=s.Connection}};
    }
    /// <summary>The wing document (XML, CONFIRMED shape): ts, wingId, four commander slots (empty elements for free slots), leaderId and, in a
    /// lobby, the lobby block (template, system, isP2Operation 0, inviteOnly, created, leader with the plain name).</summary>
    private string WingDocument(AccountState account,IReadOnlyDictionary<string,string> query,ulong wing,Lobby? current)
    {
        var now=clock();var s=Session(query,now);var id=(ulong)account.NativeUserId;
        var me=new XElement("commander",new XElement("id",id),new XElement("user_id",id),new XElement("name",HexName(account)),new XElement("leader",1),
            new XElement("xuid",""),new XElement("onlineId",""),new XElement("accountId",""),
            new XElement("session",new XElement("to",s.To),new XElement("machine_id",s.Machine),new XElement("lastPingTime",s.Ping),new XElement("server_id",s.Server),
                new XElement("session_runid",s.SessionRun),new XElement("server_runid",s.ServerRun),new XElement("connectionDetails",s.Connection)));
        var root=new XElement("data",new XElement("ts",now),new XElement("wingId",wing),
            new XElement("commanders",me,new XElement("commander",""),new XElement("commander",""),new XElement("commander","")),new XElement("leaderId",id));
        if(current is not null)
            root.Add(new XElement("lobby",new XElement("operationTemplateName",current.Template),new XElement("systemAddress",current.System),
                new XElement("isP2Operation",0),new XElement("inviteOnly",current.InviteOnly?1:0),new XElement("created",current.Created),
                new XElement("leader",new XElement("id",id),new XElement("user_id",id),new XElement("name",CommanderName(account)))));
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n"+root.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>Operations log line: template, system, operation id and phase only (never a commander id or name).</summary>
    private static void Log(string level,string name,string message,Operation? active,Lobby? current=null,params (string Key,string Value)[] extra)
    {
        var fields=new Dictionary<string,string?>();
        if(active is not null){fields["template"]=active.Template;fields["system"]=active.System.ToString(CultureInfo.InvariantCulture);
            fields["operation"]=active.Id.ToString(CultureInfo.InvariantCulture);fields["phase"]=active.Phase.ToString();}
        if(current is not null){fields["lobbyTemplate"]=current.Template;fields["lobbySystem"]=current.System.ToString(CultureInfo.InvariantCulture);
            fields["powerplay"]=current.Powerplay.ToString();fields["inviteOnly"]=current.InviteOnly.ToString();fields["locked"]=current.Locked.ToString();}
        foreach(var (key,value) in extra)fields[key]=value;
        OfflineDiagnostics.Current?.Write(level,"business.operations",name,message,fields);
    }
}
