using System.Globalization;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// OWNER TEST AID, the mission catalogue board (EDO_MISSION_CATALOGUE, default off; owner request 2026-11-22: "spawn every mission type, ground and
/// space, at Jameson Memorial, so we can walk the list of types we have not checked yet"). The value is one market id (decimal); the TEST server
/// sets 128666762 (Jameson Memorial, Shinrarta Dezhra). Empty or "0": off. Anything else: off, logged.
/// <para>At that market the board (mission board, passenger lounge and concourse terminal, one generated board as always) holds ONE offer per board
/// family the gate enables (<see cref="NativeMissionGate.Enabled"/>: the replay gate, EDO_MISSION_OPTIN and the quarantine; nothing is forced past
/// them), in a fixed order: ship board, lounge, concourse terminal, each by category then family key, so the client's tabs show the types grouped.
/// Each family generates as usual (its own context rules, destinations and checks; test mode, when on, still applies its near targets and small
/// amounts); a family that offers nothing at this station is left out and named in the log row "missions/catalogue.built" (field "missing").
/// The pass bounds, the rotations, the event director's offers, the diversity shaping and the war shaping do not apply to this board: it is a
/// checklist, not a living board. Every other market, and every board with the switch off, is unchanged. The board refreshes as usual
/// (<see cref="NativeMissionServices.BoardSeconds"/>); an accepted offer's family comes back on the next board.</para>
/// <para>Mechanics (owner 2026-11-22: "test the mechanics, there are fewer of those"): by default the board holds ONE offer per mechanic group
/// (<see cref="Groups"/>), the group's head family when it offers one, else the next member. The value "&lt;marketId&gt;:all" lists every family
/// instead. EDO_MISSION_CATALOGUE_SKIP (<see cref="SkipVariable"/>) names the groups (by name) or families (by key) already verified: they are left
/// out (unknown names are logged and ignored).</para>
/// <para>Variants: a variant with its own family key (CourierDemocracy, MassacreIllegal, the crisis families, ...) is its own offer. A name variant
/// inside one family (the giver-state names of Courier and Delivery, the PassengerBulk name draws) follows the giver as on any board; it is not
/// forced (docs/missions/TEST-CATALOGUE.md).</para>
/// </summary>
internal sealed class NativeMissionCatalogue
{
    internal const string Variable="EDO_MISSION_CATALOGUE",SkipVariable="EDO_MISSION_CATALOGUE_SKIP",AllSuffix=":all";
    /// <summary>The catalogue market (never 0).</summary>
    internal ulong Market{get;}
    /// <summary>True: one offer per family ("&lt;marketId&gt;:all"); false (default): one per mechanic group.</summary>
    internal bool EveryFamily{get;}
    /// <summary>Verified group names and family keys left out (<see cref="SkipVariable"/>), any case.</summary>
    internal IReadOnlySet<string> Skip{get;}
    private NativeMissionCatalogue(ulong market,bool everyFamily=false,IReadOnlySet<string>? skip=null)
    {Market=market;EveryFamily=everyFamily;Skip=skip??new HashSet<string>(StringComparer.OrdinalIgnoreCase);}

    /// <summary>The switch value as parsed: null when off (empty, "0" or invalid; <paramref name="valid"/> false only for an invalid value).</summary>
    internal static NativeMissionCatalogue? Parse(string? value,out bool valid,string? skip=null)
    {
        var text=(value??"").Trim();valid=true;
        if(text.Length==0||text=="0")return null;
        var every=text.EndsWith(AllSuffix,StringComparison.OrdinalIgnoreCase);
        if(every)text=text[..^AllSuffix.Length].TrimEnd();
        if(ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var market)&&market!=0)return new(market,every,ParseSkip(skip,out _));
        valid=false;return null;
    }
    /// <summary>The skip list: comma-separated group names and family keys (any case); <paramref name="unknown"/>: the tokens that name neither.</summary>
    internal static IReadOnlySet<string> ParseSkip(string? value,out IReadOnlyList<string> unknown)
    {
        var tokens=(value??"").Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        var names=Groups.Select(group=>group.Name).Concat(Groups.SelectMany(group=>group.Members).Select(family=>family.Key)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        unknown=tokens.Where(token=>!names.Contains(token)).ToArray();
        return tokens.Where(names.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
    internal static NativeMissionCatalogue? FromValue(string? value,string? skip=null)
    {
        var catalogue=Parse(value,out var valid,skip);
        if(catalogue is not null)
        {
            ParseSkip(skip,out var unknown);
            if(unknown.Count>0)
                OfflineDiagnostics.Current?.Write("warning","missions","catalogue.skip-unknown","Names in the mission catalogue skip list match no mechanic group or family; they are ignored.",
                    new Dictionary<string,string?>{["variable"]=SkipVariable,["unknown"]=string.Join(",",unknown)});
        }
        if(!valid)
            OfflineDiagnostics.Current?.Write("warning","missions","catalogue.invalid","The mission catalogue value is not a market id; the catalogue stays off.",
                new Dictionary<string,string?>{["variable"]=Variable,["length"]=(value?.Length??0).ToString(CultureInfo.InvariantCulture)});
        else if(catalogue is not null)
            OfflineDiagnostics.Current?.Write("warning","missions","catalogue.on","Mission catalogue is on: one offer per mechanic group (or per family) at this market (owner test aid).",
                new Dictionary<string,string?>{["market"]=catalogue.Market.ToString(CultureInfo.InvariantCulture),["mode"]=catalogue.EveryFamily?"families":"mechanics",
                    ["skip"]=string.Join(",",catalogue.Skip.Order(StringComparer.OrdinalIgnoreCase))});
        return catalogue;
    }

    private static readonly Lazy<NativeMissionCatalogue?> environment=new(()=>FromValue(Environment.GetEnvironmentVariable(Variable),Environment.GetEnvironmentVariable(SkipVariable)));
    private static readonly AsyncLocal<Holder?> scoped=new();
    private sealed record Holder(NativeMissionCatalogue? Catalogue);
    /// <summary>The catalogue in force: a test scope's (<see cref="Use"/>), else the environment's (read once per process).</summary>
    internal static NativeMissionCatalogue? Current=>scoped.Value is {} holder?holder.Catalogue:environment.Value;
    /// <summary>Tests: the catalogue of <paramref name="market"/> (0: off) is <see cref="Current"/> for this async flow until the scope is disposed.</summary>
    internal static IDisposable Use(ulong market,bool everyFamily=false,string? skip=null)
    {var previous=scoped.Value;scoped.Value=new(market==0?null:new(market,everyFamily,ParseSkip(skip,out _)));return new Scope(previous);}
    private sealed class Scope(Holder? previous):IDisposable{public void Dispose()=>scoped.Value=previous;}

    /// <summary>Whether <paramref name="market"/> is the catalogue market of the switch in force.</summary>
    internal static bool Covers(ulong market)=>market!=0&&Current?.Market==market;

    /// <summary>The surface a board family lists on: 0 ship board, 1 passenger lounge, 2 concourse terminal.</summary>
    internal static int Surface(NativeMissionFamily family)=>family.OnFootBoard?2:family.PassengerBoard?1:0;
    internal static string SurfaceName(NativeMissionFamily family)=>Surface(family) switch{1=>"lounge",2=>"concourse",_=>"ship"};

    // ---------------------------------------------------------------- mechanic groups (derived from the family code)
    /// <summary>One mechanic: the board families whose code runs the same flow. <see cref="Name"/> is the head family's key.</summary>
    internal sealed record Group(string Name,string Signature,IReadOnlyList<NativeMissionFamily> Members)
    {
        internal NativeMissionFamily Head=>Members[0];
    }
    /// <summary>
    /// DERIVED, not hand-written: two board families share a mechanic when they list on the same surface, their objective tables
    /// (<see cref="NativeMissionFamily.Objectives"/>) use the same objective classes (the listeners the client runs: kills, cargo checks, scans,
    /// settlement distance, crime, ...), they request the same kind of scenario encounter (<see cref="NativeMissionFamily.Encounters"/> without the
    /// _Covert/_NCD/_Offline suffix: what spawns at the site), and both are Thargoid-war families or neither is (other systems, other targets).
    /// A covert variant whose table adds the crime failure (PlayerCommittedCrime) is therefore its own mechanic; a legal/illegal pair with the same
    /// table is one. Members in head order: captured before INFERRED, legal before illegal, no named key needed, then handler order.
    /// </summary>
    internal static IReadOnlyList<Group> Groups=>groups.Value;
    private static readonly Lazy<IReadOnlyList<Group>> groups=new(()=>NativeMissionFamilies.Handlers.Where(family=>!family.NpcGiver&&family.BoardPass>=0)
        .Select((family,index)=>(Family:family,Index:index)).GroupBy(value=>Signature(value.Family))
        .Select(group=>group.OrderBy(value=>value.Family.InferredFrom is not null).ThenBy(value=>value.Family.IllegalWork).ThenBy(value=>value.Family.ExplicitOptIn)
            .ThenBy(value=>value.Index).Select(value=>value.Family).ToArray())
        .Select(members=>new Group(members[0].Key,Signature(members[0]),members))
        .OrderBy(group=>Surface(group.Head)).ThenBy(group=>group.Head.OnFootBoard?NativeOnFootBoardTabs.DigestCategory(group.Head):group.Head.Category).ThenBy(group=>group.Name,StringComparer.Ordinal)
        .ToArray());
    internal static string Signature(NativeMissionFamily family)
    {
        static string Kind(string encounter)
        {
            foreach(var suffix in new[]{"_Covert","_NCD","_Offline"})if(encounter.EndsWith(suffix,StringComparison.Ordinal))return encounter[..^suffix.Length];
            return encounter;
        }
        var war=NativeThargoidWarFamilies.Member(family)||family is NativeTwReinforcementFamily;
        return SurfaceName(family)+"|"+(war?"war":"")+"|"+string.Join(",",family.Objectives.Select(spec=>spec.Class).Distinct().Order(StringComparer.Ordinal))
            +"|"+string.Join(",",family.Encounters.Select(Kind).Distinct().Order(StringComparer.Ordinal));
    }
    internal static Group GroupOf(NativeMissionFamily family)=>Groups.First(group=>group.Members.Contains(family));

    /// <summary>The catalogue board's slots in board order, each with its candidate families (the first that places a visible offer fills it).
    /// Every-family mode: one slot per enabled family. Mechanics mode: one slot per group with an enabled member, its enabled members in head
    /// order. Skipped groups (by name) and families (by key) are left out.</summary>
    internal IReadOnlyList<(string Slot,IReadOnlyList<NativeMissionFamily> Candidates)> Slots(NativeMissionGate gate)
    {
        bool Offered(NativeMissionFamily family)=>gate.Enabled(family)&&!Skip.Contains(family.Key);
        if(EveryFamily)return Families(gate).Where(family=>!Skip.Contains(family.Key)&&!Skip.Contains(GroupOf(family).Name))
            .Select(family=>(family.Key,(IReadOnlyList<NativeMissionFamily>)[family])).ToArray();
        return Groups.Where(group=>!Skip.Contains(group.Name)).Select(group=>(group.Name,(IReadOnlyList<NativeMissionFamily>)group.Members.Where(Offered).ToArray()))
            .Where(slot=>slot.Item2.Count>0).ToArray();
    }

    /// <summary>The catalogue's families: every board family the gate enables (no NPC giver family, no server-only one), ship board, lounge, then
    /// concourse terminal, each by category then key (ordinal).</summary>
    internal static IReadOnlyList<NativeMissionFamily> Families(NativeMissionGate gate)=>NativeMissionFamilies.Enabled(gate)
        .Where(family=>!family.NpcGiver&&family.BoardPass>=0)
        .OrderBy(Surface).ThenBy(family=>family.OnFootBoard?NativeOnFootBoardTabs.DigestCategory(family):family.Category).ThenBy(family=>family.Key,StringComparer.Ordinal)
        .ToArray();
}
