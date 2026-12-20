using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The live layer of the mission context index (docs/MISSION-LOGIC-SPEC.md 6.5): never a rebuild, only sparse overrides and a read-time view.
/// <list type="bullet">
/// <item>States and influence: the system's static faction table, replaced by an <see cref="Override"/> when a writer set one, then passed
/// through <see cref="View"/> (the host's BGS overlay and live state schedule, the same view the starsystem documents serve) for the rows a query
/// touches. Cached per system and per <see cref="Epoch"/> (the schedule's hour), so caches roll over once an hour.</item>
/// <item><see cref="Invalidate"/> drops one system's cached view (the BGS tick calls it for every system it wrote); <see cref="Version"/> moves so
/// cached query results are not reused.</item>
/// <item>Site flags (megaships, tourist beacons, passenger hubs) are small sets the host answers at read time, not persisted.</item>
/// <item>Pending and recovering states are not stored statically (memory); they come only through the view (the live schedule).</item>
/// </list>
/// Thread-safe: one lock around the caches; the delegates are called outside it.
/// </summary>
internal sealed class MissionContextLive
{
    /// <summary>POLICY: cached live systems before the cache is cleared (a 50 ly neighbourhood is at most ~1,200 systems; a few origins fit, and
    /// the cache stays a few MB per world).</summary>
    internal const int MaximumCached=4096;
    private readonly Lock gate=new();
    private readonly Dictionary<int,(long Epoch,long Version,long Generation,LiveSystem System)> cache=[];
    private readonly Dictionary<ulong,long> versions=[];
    private readonly Dictionary<ulong,IReadOnlyList<EconomyFaction>> overrides=[];
    /// <summary>Moves on every change (queries cache by it); <see cref="generation"/> moves on <see cref="InvalidateAll"/> only (cached views store it).</summary>
    private long version,generation;
    private MissionContextIndex? index;

    /// <summary>The host's overlay of a system at a time (BGS, live states, conflict and colony overrides; null: the static table as built).</summary>
    internal Func<SystemEconomy,long,SystemEconomy>? View{get;init;}
    /// <summary>Site flags of a system (megaships, tourist beacons, passenger hubs) from the host's small static sets; null: none.</summary>
    internal Func<ulong,MissionSystemFlags>? Sites{get;init;}
    /// <summary>The owner's Thargoid-war list names the system; the commander's own colony system; a director event is active there (null: none).</summary>
    internal Func<ulong,bool>? ThargoidWar{get;init;}
    internal Func<ulong,bool>? OwnColonySystem{get;init;}
    internal Func<ulong,bool>? DirectorEvent{get;init;}
    /// <summary>A market of the commander's own colony (system, market, controlling faction; <see cref="INativeMissionWorld.OwnColony"/>); null: none.</summary>
    internal Func<ulong,ulong,string,bool>? OwnColony{get;init;}
    /// <summary>Markets without a mission board (engineer workshops, dark stations; <see cref="INativeMissionWorld.MissionStation"/>); null: none.</summary>
    internal Func<ulong,bool>? NoMissionBoard{get;init;}
    /// <summary>The passenger route table for hub lanes (null: the bundled table).</summary>
    internal NativePassengerRouteTable? Routes{get;init;}

    internal void Attach(MissionContextIndex owner)=>index=owner;
    /// <summary>The state epoch: the hour of <paramref name="now"/> (unix seconds).</summary>
    internal static long Epoch(long now)=>Math.DivRem(now,3600,out var rest) is var hour&&rest<0?hour-1:hour;
    internal long Version{get{lock(gate)return version;}}
    internal int Cached{get{lock(gate)return cache.Count;}}

    /// <summary>Drops one system's cached view.</summary>
    internal void Invalidate(ulong system)
    {
        system&=FactionIdentity.SystemMask;
        lock(gate){versions[system]=versions.GetValueOrDefault(system)+1;version++;}
    }
    /// <summary>Drops every cached view (a writer that cannot name its systems, e.g. a BGS state read again from another revision).</summary>
    internal void InvalidateAll(){lock(gate){cache.Clear();version++;generation++;}}
    /// <summary>Replaces a system's faction table (influence, states, government) until <see cref="ClearOverride"/>; the view still applies on top.</summary>
    internal void Override(ulong system,IReadOnlyList<EconomyFaction> factions)
    {
        system&=FactionIdentity.SystemMask;
        lock(gate){overrides[system]=factions;versions[system]=versions.GetValueOrDefault(system)+1;version++;}
    }
    internal void ClearOverride(ulong system)
    {
        system&=FactionIdentity.SystemMask;
        lock(gate){if(overrides.Remove(system)){versions[system]=versions.GetValueOrDefault(system)+1;version++;}}
    }
    internal bool MissionStation(ulong market)=>NoMissionBoard?.Invoke(market)!=true;
    /// <summary>The flags that need no live faction table (the site set, the war list, own colony, director events): cheap for a whole neighbourhood.</summary>
    internal MissionSystemFlags CheapFlags(ulong address)
    {
        var flags=Sites?.Invoke(address)??MissionSystemFlags.None;
        if(ThargoidWar?.Invoke(address)==true)flags|=MissionSystemFlags.ThargoidWar;
        if(OwnColonySystem?.Invoke(address)==true)flags|=MissionSystemFlags.OwnColony;
        if(DirectorEvent?.Invoke(address)==true)flags|=MissionSystemFlags.DirectorEvent;
        return flags;
    }
    internal bool OwnColonyMarket(ulong system,ulong market,string faction)=>OwnColony?.Invoke(system,market,faction)==true;

    /// <summary>Live system flags: wars and elections from the live states, the site set, the Thargoid war, own colony and director events.</summary>
    internal MissionSystemFlags Flags(int row,ulong address,long now)
    {
        var flags=CheapFlags(address);
        var live=System(row,now);
        uint all=0;for(var f=0;f<live.Count;f++)all|=live.Active(f);
        if((all&WarBit)!=0)flags|=MissionSystemFlags.War;
        if((all&CivilWarBit)!=0)flags|=MissionSystemFlags.CivilWar;
        if((all&ElectionBit)!=0)flags|=MissionSystemFlags.Election;
        return flags;
    }
    private static readonly uint WarBit=MissionContextCodes.StateBit("War"),CivilWarBit=MissionContextCodes.StateBit("Civil War"),ElectionBit=MissionContextCodes.StateBit("Election");

    /// <summary>The live faction table of a system row at <paramref name="now"/> (cached per epoch and system version).</summary>
    internal LiveSystem System(int row,long now)
    {
        var owner=index??throw new InvalidOperationException("The live layer is not attached to an index.");
        var address=owner.SystemAddress(row);
        var epoch=Epoch(now);
        IReadOnlyList<EconomyFaction>? replaced;long systemVersion,systemGeneration;
        lock(gate)
        {
            systemVersion=versions.GetValueOrDefault(address);systemGeneration=generation;
            if(cache.TryGetValue(row,out var known)&&known.Epoch==epoch&&known.Version==systemVersion&&known.Generation==systemGeneration)return known.System;
            replaced=overrides.GetValueOrDefault(address);
        }
        var built=Build(owner,row,address,replaced,now);
        lock(gate)
        {
            // A view built before an InvalidateAll is returned once but never stored.
            if(generation==systemGeneration&&versions.GetValueOrDefault(address)==systemVersion)
            {
                if(cache.Count>=MaximumCached)cache.Clear();
                cache[row]=(epoch,systemVersion,systemGeneration,built);
            }
        }
        return built;
    }

    private LiveSystem Build(MissionContextIndex owner,int row,ulong address,IReadOnlyList<EconomyFaction>? replaced,long now)
    {
        if(replaced is null&&View is null)
        {
            // The static table as built: no allocation beyond the small arrays.
            var (start,count)=owner.SystemFactions(row);
            var result=new LiveSystem(owner,count);
            for(var f=0;f<count;f++)
                result.Set(f,owner.FactionNameId(start+f),null,owner.FactionInfluence(start+f),owner.FactionGovernment(start+f),owner.FactionAllegiance(start+f),
                    owner.FactionActive(start+f),0);
            result.Controller=owner.SystemController(row) is var c and >=0?c-start:-1;
            return result;
        }
        var system=replaced is null?Rebuild(owner,row,address):Wrap(owner,row,address,replaced);
        if(View is {} view)
            try{system=view(system,now);}
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","missions","mci.view.failed","The live view of a system failed; the index serves its static table.",
                    new Dictionary<string,string?>{["system"]=address.ToString(global::System.Globalization.CultureInfo.InvariantCulture)},error);
            }
        var factions=system.Factions;
        var live=new LiveSystem(owner,Math.Min(factions.Count,MissionContextIndex.MaximumFactions));
        for(var f=0;f<live.Count;f++)
        {
            var faction=factions[f];
            var id=owner.FactionId(faction.Name);
            live.Set(f,id,id<0?faction.Name:null,faction.Influence??0,MissionContextCodes.Government(faction.Government),MissionContextCodes.Allegiance(faction.Allegiance),
                MissionContextCodes.StateMask(faction.ActiveStates)|(faction.ActiveStates.Count==0?MissionContextCodes.StateBit(faction.State):0),MissionContextCodes.StateMask(faction.PendingStates));
            if(faction.Name==system.ControllingFaction?.Name)live.Controller=f;
        }
        return live;
    }
    private static readonly string[] GovernmentNames=["","Anarchy","Democracy","Corporate","Communism","Feudal","Dictatorship","Theocracy","Cooperative","Patronage","Confederacy",
        "Prison Colony","Prison","Engineer","Private Ownership","None"];
    private static readonly string[] AllegianceNames=["","Federation","Empire","Alliance","Independent","Pilots Federation","Thargoid","Guardian","None"];
    /// <summary>The static row as a minimal system (no markets) for the view.</summary>
    private static SystemEconomy Rebuild(MissionContextIndex owner,int row,ulong address)
    {
        var (start,count)=owner.SystemFactions(row);
        var factions=new EconomyFaction[count];
        for(var f=0;f<count;f++)
        {
            var states=MissionContextCodes.StateList(owner.FactionActive(start+f)).ToArray();
            factions[f]=new EconomyFaction(owner.FactionName(owner.FactionNameId(start+f)),states.Length>0?states[0]:"None",states)
            {
                Influence=owner.FactionInfluence(start+f),Government=GovernmentNames[Math.Min(owner.FactionGovernment(start+f),GovernmentNames.Length-1)],
                Allegiance=AllegianceNames[Math.Min(owner.FactionAllegiance(start+f),AllegianceNames.Length-1)],
            };
        }
        var controller=owner.SystemController(row) is var c and >=0?factions[c-start]:null;
        return Wrap(owner,row,address,factions,controller);
    }
    private static SystemEconomy Wrap(MissionContextIndex owner,int row,ulong address,IReadOnlyList<EconomyFaction> factions,EconomyFaction? controller=null)
    {
        controller??=owner.SystemController(row) is var c and >=0&&owner.FactionName(owner.FactionNameId(c)) is var name?factions.FirstOrDefault(f=>f.Name==name):null;
        return new SystemEconomy(address,"",factions,controller,[])
        {
            PrimaryEconomy=MissionContextCodes.Name(MissionContextCodes.Economies,owner.SystemEconomy(row)),SecondaryEconomy=MissionContextCodes.Name(MissionContextCodes.Economies,owner.SystemEconomy2(row)),
            Security=owner.SystemSecurity(row).ToString(),
        };
    }

    /// <summary>A system's live faction table: name ids into the index (or the name itself for a faction only the live view knows), influence, codes, states.</summary>
    internal sealed class LiveSystem(MissionContextIndex owner,int count)
    {
        private readonly int[] ids=new int[count];private readonly string?[] names=new string?[count];private readonly double[] influence=new double[count];
        private readonly byte[] government=new byte[count],allegiance=new byte[count];private readonly uint[] active=new uint[count],pending=new uint[count];
        internal int Count{get;}=count;
        internal int Controller{get;set;}=-1;
        internal void Set(int f,int id,string? name,double value,byte gov,byte all,uint states,uint next){ids[f]=id;names[f]=name;influence[f]=value;government[f]=gov;allegiance[f]=all;active[f]=states;pending[f]=next;}
        internal int NameId(int f)=>ids[f];
        /// <summary>The live entry of an indexed faction name (-1: not present now).</summary>
        internal int Find(int nameId){for(var f=0;f<Count;f++)if(ids[f]==nameId)return f;return -1;}
        internal string Name(int f)=>names[f]??(ids[f]>=0?owner.FactionName(ids[f]):"");
        internal double Influence(int f)=>influence[f];
        internal byte Government(int f)=>government[f];
        internal byte Allegiance(int f)=>allegiance[f];
        internal uint Active(int f)=>active[f];
        internal uint Pending(int f)=>pending[f];
    }
}
