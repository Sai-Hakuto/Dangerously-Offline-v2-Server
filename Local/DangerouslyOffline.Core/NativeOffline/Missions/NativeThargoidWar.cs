using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>The war phase of a listed system (docs/TW-MISSIONS-SPEC.md section 4.4; the names of the client's Thargoid system states).</summary>
internal enum NativeThargoidWarPhase{Alert,Invasion,Controlled,Recovery}
/// <summary>
/// The state of a station in a listed system (the first four: the suffixes of the Mission_TW_* template names). Abandoned, Offline and BurningHuman
/// (docs/STATION-STATES.md) are looks only: no Thargoid-war family has a giver or a destination there. New values are appended so no earlier
/// ordinal moves.
/// </summary>
internal enum NativeThargoidStationState{Normal,UnderAttack,Burning,Repairing,Abandoned,Offline,BurningHuman}
/// <summary>Where the non-passenger TW families list (docs/TW-WAR-BOARDS-SPEC.md section 4): their analogue's section (owner 2026-11-18, the default) or the
/// Thargoid tab (category 45, the 2026-11-07 placement). Passenger TW families are lounge offers either way.</summary>
internal enum NativeThargoidBoardTabs{Sections,Thargoid}

/// <summary>
/// The Thargoid-war stand-in (EDO_TW_WAR, docs/TW-MISSIONS-SPEC.md section 4.4; owner decision maintainer 2026-11-07: the war exists only on the mission
/// board). An owner-set list of "war" systems with a phase each and optional station states. It changes which Mission_TW_* offers a giver
/// generates and which phase suffix their template name carries. By itself it writes nothing into the starsystem documents, the station data or the
/// Thargoid digest, so the client shows no Thargoid state unless EDO_TW_WORLD is on (POLICY).
/// <para>Value: absent or empty = no war systems (every TW family offers nothing); a path to an <c>edo-tw-war/1</c> JSON file; or the test form
/// <c>here:&lt;Phase&gt;[/&lt;StationState&gt;]</c> (the current system of every board is a war system with that phase). The file (never the here: form) also drives the opt-in world view
/// EDO_TW_WORLD (<see cref="NativeThargoidWorld"/>, off by default). Read once per process
/// (<see cref="FromEnvironment"/>). Fail closed: an unreadable or invalid value means no war systems and is logged once.</para>
/// <para>Default station state when the file names none (POLICY): Alert → Normal, Invasion → UnderAttack, Controlled → none (no TW giver),
/// Recovery → Repairing.</para>
/// </summary>
internal sealed class NativeThargoidWar
{
    internal const string Variable="EDO_TW_WAR",Format="edo-tw-war/1",HerePrefix="here:";
    /// <summary>
    /// INFERRED (static RE of build 334925 plus the captured board queries; Part A of the TW implementation, 2026-11-07): the mission category of the
    /// starport board's "Thargoid" tab (MissionUtil_Categories_StarportServices_Thargoid).
    /// <para>EVIDENCE 1: the client's category → mission icon switch (function at RVA 0x46B91C0, cases 0..72) maps case 0x2D (45) to
    /// "MissionIcons(Large)_KillThargoids" (.rdata RVA 0x55ECAB8, read at 0x46BAC77); the same switch maps every category this server serves to a
    /// matching icon (42 FinancialAid_Legal, 43 KillAnywhere_Legal, 46 Mining, 51 Salvage_Legal, 54 TransportData_Legal, 55 TransportGoods_Legal,
    /// 70 TransportGoods_Illegal, 37 Passenger_VIP_Tourist).</para>
    /// <para>EVIDENCE 2 (private captures 2026-11-07, ship-board queries u8_10 0): the "All" tab asks for 41..46, 48..55, 59, 61..72; the five other
    /// starport tabs seen (Combat, Aid, Transportation legal/illegal, Disruption) ask for every one of those except 45. 45 is the only "All" category
    /// no captured tab asks for, and the starport tab list has exactly one tab not captured (Thargoid; the board showed no TW offer in 2026).</para>
    /// <para>NOT PROVEN: the Thargoid tab's own query (never captured) and whether the client shows that tab without a Thargoid system state. Safe
    /// either way: no captured analogue-tab query names 45, so a TW offer never appears in an analogue tab (owner decision 2026-11-07); at worst it
    /// lists under "All" only. Live check L1.</para>
    /// </summary>
    internal const uint Category=45;
    /// <summary>Private bounds of the war file.</summary>
    internal const int MaximumFileBytes=256*1024,MaximumSystems=256,MaximumStations=64,MaximumNameLength=128;
    internal const double MaximumRewardScale=10,MaximumMassacreRadiusLy=500;

    /// <summary>One listed system: its id64 (0 when named) or name, its phase and the named station states (market id or name → state).</summary>
    internal sealed record WarSystem(ulong Address,string Name,NativeThargoidWarPhase Phase,IReadOnlyDictionary<string,NativeThargoidStationState> Stations)
    {
        /// <summary>The file's optional "titan" member: the digest row carries titan_system (only EDO_TW_WORLD reads it; EVIDENCE parser 3A6E340 needs no other member).</summary>
        internal bool Titan{get;init;}
        /// <summary>The file's optional "axZones" member: the AX conflict zone tiers of this system (docs/TW-WAR-BOARDS-SPEC.md section 7; only EDO_TW_WORLD
        /// reads it). Null: the phase default (<see cref="NativeAxZones.Default"/>); empty: none.</summary>
        internal IReadOnlyList<string>? AxZones{get;init;}
        /// <summary>Unix seconds of this entry's last change (0: the file's write time applies): an escalation front's stage change (docs/TW-WAR-BOARDS-SPEC.md
        /// section 15.6) moves its document's lastChanged to it.</summary>
        internal long Modified{get;init;}
        /// <summary>The station state of an unnamed station, in place of the phase default (<see cref="Default"/>); null: the phase default. The escalation
        /// serves Burning for Controlled (never a dark look, section 15.1).</summary>
        internal NativeThargoidStationState? StationDefault{get;init;}
        /// <summary>True for an entry of the war escalation (section 15), false for the file's own.</summary>
        internal bool Escalated{get;init;}
        /// <summary>Actual campaign timing and credited effort. A static war entry has neither.</summary>
        internal long? StageDue{get;init;}
        internal double? Progress{get;init;}
    }

    /// <summary>The effective war list: the file's systems, then the escalation's fronts the file does not name (section 15.6). Swapped whole
    /// (<see cref="SetEscalated"/>), so a reader holding one list sees one consistent set.</summary>
    internal IReadOnlyList<WarSystem> Systems=>ReadListing().Systems;
    private Listing listing;
    private readonly NativeThargoidWar? parent;
    private readonly ManualWorld? manual;
    private Listing ReadListing()
    {
        if(parent is null||manual is null)return Volatile.Read(ref listing);
        var source=parent.ReadListing();
        var stamp=manual.FrontStamp;
        if(stamp==0)return source;
        var revision=unchecked(stamp*1_000_003+source.Revision);
        var read=Volatile.Read(ref listing);
        if(read.Revision==revision)return read;
        var next=new Listing(manual.Fronts(source.Systems),revision);
        Volatile.Write(ref listing,next);
        return next;
    }
    private readonly object listingGate=new();
    /// <summary>The list and its revision, swapped as one object so a reader never pairs an old list with a new revision.</summary>
    private sealed record Listing(IReadOnlyList<WarSystem> Systems,long Revision);
    /// <summary>The war file's own systems (or none), never the escalation's.</summary>
    internal IReadOnlyList<WarSystem> FileSystems{get;}
    /// <summary>True for the escalatable copy <see cref="Escalatable"/> (EDO_TW_ESCALATION on); the file's own instance is never changed.</summary>
    internal bool Escalating{get;private init;}
    /// <summary>The built-in multi-region campaign owns the opening attack instead of pinning it to the file.</summary>
    internal bool Campaign{get;private init;}
    /// <summary>Moves with every <see cref="SetEscalated"/> (a reader's cache key).</summary>
    internal long Revision=>ReadListing().Revision;
    /// <summary>The "here:" test form: the phase of the current system and the station state of every station (null: the phase default).</summary>
    internal (NativeThargoidWarPhase Phase,NativeThargoidStationState? Station)? Here{get;}
    /// <summary>POLICY: the factor applied to each TW family's analogue reward fit (default 1.0; owner-tunable, 0 &lt; x ≤ 10).</summary>
    internal double RewardScale{get;}
    /// <summary>POLICY (section 4.4): how far (ly) from a giver outside the war a listed system may be for TW_Delivery (and the later TW_Massacre) to target
    /// it (default 20, 0 &lt; x ≤ 500).</summary>
    internal double MassacreRadiusLy{get;}
    /// <summary>POLICY (docs/TW-WAR-BOARDS-SPEC.md section 3): how far (ly) a listed Alert or Invasion system may be for a board outside it to count as a neighbour
    /// (fewer pirate offers, the reinforcement family). Default: <see cref="MassacreRadiusLy"/>; 0 &lt; x &lt;= 500.</summary>
    internal double NeighbourRadiusLy{get;private init;}
    /// <summary>The file's "boardTabs" member (default <see cref="NativeThargoidBoardTabs.Sections"/>).</summary>
    internal NativeThargoidBoardTabs BoardTabs{get;private init;}
    internal bool Configured=>Systems.Count>0||Here is not null;
    /// <summary>Unix seconds the war file was last written (0: not read from a file); an edited file moves listed documents' lastChanged forward.</summary>
    internal long FileWritten{get;private set;}

    private NativeThargoidWar(IReadOnlyList<WarSystem> systems,(NativeThargoidWarPhase,NativeThargoidStationState?)? here,double rewardScale,double massacreRadiusLy)
    {listing=new(systems,0);FileSystems=systems;Here=here;RewardScale=rewardScale;MassacreRadiusLy=massacreRadiusLy;NeighbourRadiusLy=massacreRadiusLy;}

    // A session view follows changes to its parent while leaving the global war singleton untouched.
    private NativeThargoidWar(NativeThargoidWar source,ManualWorld world)
        :this(source.FileSystems,source.Here,source.RewardScale,source.MassacreRadiusLy)
    {
        parent=source;manual=world;NeighbourRadiusLy=source.NeighbourRadiusLy;
        BoardTabs=source.BoardTabs;FileWritten=source.FileWritten;
    }
    internal NativeThargoidWar WithScenarios(ManualWorld? world)=>world is {HasInvasions:true}?new(this,world):this;

    // ---------------------------------------------------------------- the escalation (docs/TW-WAR-BOARDS-SPEC.md section 15)
    /// <summary>A fresh copy of this war list that the escalation may extend (<see cref="SetEscalated"/>); this instance stays as it is.</summary>
    internal NativeThargoidWar Escalatable(bool campaign=false)=>new(campaign?[]:FileSystems,Here,RewardScale,MassacreRadiusLy)
        {NeighbourRadiusLy=NeighbourRadiusLy,BoardTabs=BoardTabs,FileWritten=FileWritten,Escalating=true,Campaign=campaign};
    /// <summary>Replaces the escalation's entries: the effective list is the file's systems, then every front the file does not name.</summary>
    internal void SetEscalated(IReadOnlyList<WarSystem> fronts)
    {
        if(!Escalating)throw new InvalidOperationException("Only the escalatable copy of a war list takes escalation fronts.");
        lock(listingGate)Volatile.Write(ref listing,new(FileSystems.Concat(fronts.Where(front=>!FileNames(front.Address,front.Name))).ToArray(),listing.Revision+1));
    }
    /// <summary>True when the war file names the system (by id64, or by name for a file entry written by name): static entries win (section 15.2).</summary>
    internal bool FileNames(ulong address,string name)=>FileSystems.Any(listed=>listed.Address!=0?address!=0&&Same(listed.Address,address)
        :name.Length>0&&listed.Name.Equals(name,StringComparison.OrdinalIgnoreCase));
    internal static NativeThargoidWar None{get;}=new([],null,1.0,20);

    // ---------------------------------------------------------------- lookups
    /// <summary>The phase of <paramref name="system"/> (id64, name), or null when it is not a war system. <paramref name="boardSystem"/>: the system of
    /// the board being built (the "here:" form makes it a war system).</summary>
    internal NativeThargoidWarPhase? PhaseOf(ulong system,string systemName,ulong boardSystem)
    {
        if(Here is {} here&&Same(system,boardSystem))return here.Phase;
        return Find(system,systemName)?.Phase;
    }
    internal bool IsWarSystem(ulong system,string systemName,ulong boardSystem)=>PhaseOf(system,systemName,boardSystem) is not null;
    /// <summary>
    /// The war state of the docked giver station (the board's market in the board's system), or null when the giver offers no TW mission: not a
    /// war system, or a station whose state is none (Controlled without a named state). A named station state wins over the phase default.
    /// </summary>
    internal (NativeThargoidWarPhase Phase,NativeThargoidStationState Station)? GiverState(NativeMissionContext context)=>
        StationState(context.System,context.SystemName,context.Market,context.MarketName,context.System) is {Station:{} station} found?(found.Phase,station):null;
    /// <summary>
    /// The war state of any station (market id and name in a system; <paramref name="boardSystem"/> as for <see cref="PhaseOf"/>): null when its
    /// system is not a war system; else the phase and the station state (a named state wins over the phase default; null when the phase gives none,
    /// Controlled without a named state). In the "here:" form every station of the board's system has the given state or the phase default.
    /// </summary>
    internal (NativeThargoidWarPhase Phase,NativeThargoidStationState? Station)? StationState(ulong system,string systemName,ulong market,string marketName,ulong boardSystem)
    {
        if(Here is {} here&&Same(system,boardSystem))return (here.Phase,here.Station??Default(here.Phase));
        if(Find(system,systemName) is not {} listed)return null;
        var named=listed.Stations.TryGetValue(market.ToString(CultureInfo.InvariantCulture),out var byId)?byId
            :listed.Stations.FirstOrDefault(pair=>pair.Key.Equals(marketName,StringComparison.OrdinalIgnoreCase)) is {Key:not null} byName?byName.Value
            :(NativeThargoidStationState?)null;
        return (listed.Phase,named??listed.StationDefault??Default(listed.Phase));
    }
    /// <summary>
    /// A station no commander can use: no services and no docking (EVIDENCE: the official Wellington capture of 2026-11-17, whose <c>tw_abandoned</c>
    /// markets list no services and refuse docking; Offline INFERRED alike). Such a station is never a mission destination and never the pilot's own
    /// station (docs/STATION-STATES.md, safety rules).
    /// </summary>
    internal static bool Dark(NativeThargoidStationState? station)=>station is NativeThargoidStationState.Abandoned or NativeThargoidStationState.Offline;
    /// <summary>
    /// The allow-list of TW_Delivery destinations: a station whose state is Normal or UnderAttack (POLICY spec 4.4; an allow-list, so Burning,
    /// Repairing and every look-only state - Abandoned, Offline, BurningHuman - stay out).
    /// </summary>
    internal static bool SupplyTarget(NativeThargoidStationState? station)=>station is NativeThargoidStationState.Normal or NativeThargoidStationState.UnderAttack;
    /// <summary>
    /// The allow-list of TW_Massacre destination stations: the four Thargoid-war states (the kill happens in the system; the station only names it).
    /// The look-only states (Abandoned, Offline, BurningHuman) stay out.
    /// </summary>
    internal static bool CombatTarget(NativeThargoidStationState? station)=>station is NativeThargoidStationState.Normal or NativeThargoidStationState.UnderAttack
        or NativeThargoidStationState.Burning or NativeThargoidStationState.Repairing;
    /// <summary>POLICY default station state of a phase (see the class summary).</summary>
    internal static NativeThargoidStationState? Default(NativeThargoidWarPhase phase)=>phase switch
    {
        NativeThargoidWarPhase.Alert=>NativeThargoidStationState.Normal,
        NativeThargoidWarPhase.Invasion=>NativeThargoidStationState.UnderAttack,
        NativeThargoidWarPhase.Recovery=>NativeThargoidStationState.Repairing,
        _=>null,
    };
    /// <summary>The listed entry of a system (id64 or name), or null; the "here:" form lists none.</summary>
    internal WarSystem? Listed(ulong system,string systemName)=>Find(system,systemName);
    private WarSystem? Find(ulong system,string systemName)=>Systems.FirstOrDefault(value=>value.Address!=0?Same(value.Address,system)
        :value.Name.Equals(systemName,StringComparison.OrdinalIgnoreCase));
    private static bool Same(ulong a,ulong b)=>(a&FactionIdentity.SystemMask)==(b&FactionIdentity.SystemMask);

    // ---------------------------------------------------------------- the switch
    private static readonly Lazy<NativeThargoidWar> environment=new(()=>NativeThargoidEscalation.Wrap(FromValue(Environment.GetEnvironmentVariable(Variable)),
        Environment.GetEnvironmentVariable(NativeThargoidEscalation.Variable)));
    /// <summary>The environment's war list, read once per backend process: the file's list itself, or its escalatable copy when EDO_TW_ESCALATION is on
    /// (<see cref="NativeThargoidEscalation.Wrap"/>).</summary>
    internal static NativeThargoidWar FromEnvironment()=>environment.Value;
    /// <summary>Resolves a switch value (fail closed: an invalid value is logged and gives <see cref="None"/>).</summary>
    internal static NativeThargoidWar FromValue(string? value)
    {
        var text=(value??"").Trim();
        if(text.Length==0)return None;
        try
        {
            var war=text.StartsWith(HerePrefix,StringComparison.OrdinalIgnoreCase)?ParseHere(text[HerePrefix.Length..]):ParseFile(text);
            OfflineDiagnostics.Current?.Write("warning","missions","tw.war","The Thargoid-war stand-in is on (owner list).",
                new Dictionary<string,string?>{["systems"]=war.Systems.Count.ToString(CultureInfo.InvariantCulture),["here"]=war.Here?.Phase.ToString(),
                    ["rewardScale"]=war.RewardScale.ToString("F3",CultureInfo.InvariantCulture)});
            return war;
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","missions","tw.invalid","EDO_TW_WAR could not be used; no system is at war.",
                new Dictionary<string,string?>{["reason"]=error.Message});
            return None;
        }
    }
    /// <summary>The "here:&lt;Phase&gt;[/&lt;StationState&gt;]" test form (names in any case). Throws InvalidDataException on any defect.</summary>
    internal static NativeThargoidWar ParseHere(string value)
    {
        var parts=value.Split('/');
        if(parts.Length is 0 or >2)throw Invalid("here");
        NativeThargoidStationState? station=parts.Length==2?State(parts[1]):null;
        return new([],(Phase(parts[0]),station),1.0,20);
    }
    /// <summary>A phase or station-state name: letters only (no numeric or combined enum forms), any case.</summary>
    private static NativeThargoidWarPhase Phase(string? value)=>
        value is {Length:>0}&&value.All(char.IsAsciiLetter)&&Enum.TryParse<NativeThargoidWarPhase>(value,true,out var phase)?phase:throw Invalid("phase");
    private static NativeThargoidStationState State(string? value)=>
        value is {Length:>0}&&value.All(char.IsAsciiLetter)&&Enum.TryParse<NativeThargoidStationState>(value,true,out var state)?state:throw Invalid("station state");
    private static NativeThargoidWar ParseFile(string path)
    {
        var info=new FileInfo(path);
        if(!info.Exists||info.Length>MaximumFileBytes)throw new InvalidDataException("The war file is missing or exceeds its bound.");
        var war=Parse(File.ReadAllBytes(info.FullName));
        war.FileWritten=new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds();
        return war;
    }
    /// <summary>Parses an edo-tw-war/1 document (format and systems required). Throws InvalidDataException on any defect.</summary>
    internal static NativeThargoidWar Parse(byte[] content)
    {
        if(content.Length is 0 or >MaximumFileBytes)throw new InvalidDataException("The war file is empty or exceeds its bound.");
        using var document=JsonDocument.Parse(content,new JsonDocumentOptions{MaxDepth=8});
        var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object)throw Invalid("root");
        string? format=null;List<WarSystem>? systems=null;double scale=1.0,radius=20;double? neighbours=null;var tabs=NativeThargoidBoardTabs.Sections;
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var member in root.EnumerateObject())
        {
            if(!seen.Add(member.Name))throw Invalid(member.Name);
            switch(member.Name)
            {
                case "format":format=member.Value.ValueKind==JsonValueKind.String?member.Value.GetString():throw Invalid("format");break;
                case "systems":systems=ParseSystems(member.Value);break;
                case "rewardScale":scale=Number(member.Value,"rewardScale",MaximumRewardScale);break;
                case "massacreRadiusLy":radius=Number(member.Value,"massacreRadiusLy",MaximumMassacreRadiusLy);break;
                case "neighbourRadiusLy":neighbours=Number(member.Value,"neighbourRadiusLy",MaximumMassacreRadiusLy);break;
                case "boardTabs":tabs=member.Value.ValueKind==JsonValueKind.String&&member.Value.GetString() is {Length:>0} text&&text.All(char.IsAsciiLetter)
                    &&Enum.TryParse<NativeThargoidBoardTabs>(text,true,out var parsed)?parsed:throw Invalid("boardTabs");break;
                default:throw Invalid(member.Name);
            }
        }
        if(format!=Format)throw Invalid("format");
        if(systems is null)throw Invalid("systems");
        return new(systems,null,scale,radius){NeighbourRadiusLy=neighbours??radius,BoardTabs=tabs};
    }
    private static List<WarSystem> ParseSystems(JsonElement value)
    {
        if(value.ValueKind!=JsonValueKind.Array||value.GetArrayLength()>MaximumSystems)throw Invalid("systems");
        var list=new List<WarSystem>();
        foreach(var item in value.EnumerateArray())
        {
            if(item.ValueKind!=JsonValueKind.Object)throw Invalid("systems");
            string? system=null;NativeThargoidWarPhase? phase=null;Dictionary<string,NativeThargoidStationState>? stations=null;bool? titan=null;List<string>? zones=null;
            foreach(var member in item.EnumerateObject())
                switch(member.Name)
                {
                    case "system" when system is null:system=Name(member.Value,"system");break;
                    case "phase" when phase is null:phase=member.Value.ValueKind==JsonValueKind.String?Phase(member.Value.GetString()):throw Invalid("phase");break;
                    case "axZones" when zones is null:zones=NativeAxZones.ParseTiers(member.Value)??throw Invalid("axZones");break;
                    case "titan" when titan is null:titan=member.Value.ValueKind is JsonValueKind.True or JsonValueKind.False?member.Value.GetBoolean():throw Invalid("titan");break;
                    case "stations" when stations is null:
                        if(member.Value.ValueKind!=JsonValueKind.Object)throw Invalid("stations");
                        stations=new(StringComparer.OrdinalIgnoreCase);
                        foreach(var station in member.Value.EnumerateObject())
                        {
                            if(stations.Count>=MaximumStations||station.Name.Trim().Length is 0 or >MaximumNameLength||station.Name.Any(char.IsControl)||station.Value.ValueKind!=JsonValueKind.String
                                ||!stations.TryAdd(station.Name.Trim(),State(station.Value.GetString())))throw Invalid("stations");
                        }
                        break;
                    default:throw Invalid("systems."+member.Name);
                }
            if(system is null||phase is null)throw Invalid("systems");
            var address=system.All(char.IsAsciiDigit)&&ulong.TryParse(system,NumberStyles.None,CultureInfo.InvariantCulture,out var id)&&id!=0?id:0UL;
            list.Add(new(address,address!=0?"":system,phase.Value,stations??new Dictionary<string,NativeThargoidStationState>()){Titan=titan==true,AxZones=zones});
        }
        return list;
    }
    private static string Name(JsonElement value,string member)=>
        value.ValueKind==JsonValueKind.String&&value.GetString()?.Trim() is {Length:>0 and <=MaximumNameLength} text&&text.All(c=>!char.IsControl(c))?text:throw Invalid(member);
    private static double Number(JsonElement value,string member,double maximum)=>
        value.ValueKind==JsonValueKind.Number&&value.TryGetDouble(out var number)&&double.IsFinite(number)&&number>0&&number<=maximum?number:throw Invalid(member);
    private static InvalidDataException Invalid(string member)=>new("Invalid war file member: "+member+".");
}
