using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The host side of the live state schedule (docs/ECONOMY-LIVE.md, server.json <c>online.economy.liveStates</c>, default off): the
/// <see cref="ILiveStateSource"/> over the economy pack's snapshot time, applied once per system view right after the BGS overlay, in every place
/// that overlay is applied (market view, starsystem documents, and through the market view the mission world, news and taxi systems).
/// Pinned (verbatim official) systems never take it. Never throws: a failure serves the system as it came in (logged once).
/// </summary>
internal sealed class NativeLiveStates
{
    private readonly Func<long?> snapshotUnix;
    private readonly Func<long> clock;
    private readonly LiveStateOptions options;
    private readonly BgsOptions bgs;
    private readonly Lock gate=new();
    private (long Snapshot,ILiveStateSource Source)? current;
    private (long Snapshot,ILiveStateSource Source)? schedule;
    private bool reported;
    /// <summary>Systems the schedule never touches (the host's pinned official documents); null: none.</summary>
    internal Func<ulong,bool>? Excluded{get;init;}
    /// <summary>Phase 4 hook: a source that replaces the closed-form schedule over the same snapshot (null: <see cref="LiveStateSchedule"/>).</summary>
    internal Func<long,ILiveStateSource>? Factory{get;init;}

    /// <param name="snapshotUnix">The economy pack's build time (null while no pack is open: the system is served unchanged).</param>
    /// <param name="clock">Unix seconds.</param>
    /// <param name="bgs">The BGS tick window the schedule's transitions follow (the BGS service's options, so EDO_BGS_TICK applies too).</param>
    internal NativeLiveStates(Func<long?> snapshotUnix,Func<long> clock,LiveStateOptions? options=null,BgsOptions? bgs=null)
    {
        this.snapshotUnix=snapshotUnix;this.clock=clock;this.options=options??LiveStateOptions.Default;this.options.Validate();
        this.bgs=bgs??BgsOptions.Default;this.bgs.Validate();
    }
    internal BgsOptions Bgs=>bgs;
    /// <summary>The settings a served state depends on besides the clock (digest generation key, NativeDailyDigestServices): the options, the BGS window and
    /// whether impact and the director's source are on. Impact values themselves change with play; a digest generation keeps the hour's first build.</summary>
    internal string Fingerprint=>string.Join('|',options.ToString(),bgs.ToString(),Impact is null?"no-impact":"impact",Factory is null?"schedule":"director");
    internal LiveStateOptions Options=>options;
    /// <summary>The live impact record of a faction of a system (<see cref="NativeBgsServices.ImpactOf"/>), for readers that build a faction from a digest row; null: off.</summary>
    internal Func<ulong,string,BgsFactionImpact?>? Impact{get;init;}
    /// <summary>A faction built from a digest row, with its live impact record (the same states and relief the system view applies).</summary>
    internal EconomyFaction WithImpact(ulong address,EconomyFaction faction)=>Impact?.Invoke(address,faction.Name) is {} impact?faction with{Impact=impact}:faction;
    /// <summary>The pack's snapshot time (null while no pack is open).</summary>
    internal long? SnapshotUnix=>snapshotUnix();
    /// <summary>The undecorated schedule (never the director's marks): the neighbour field's sources read this, so a state a director event set is not spread twice (docs/EVENT-DIRECTOR-SPEC.md 4.2 "no self-reading").</summary>
    internal ILiveStateSource? Schedule
    {
        get
        {
            if(Factory is null)return Source;
            if(snapshotUnix() is not long snapshot||snapshot<=0)return null;
            lock(gate)
            {
                if(schedule is {} known&&known.Snapshot==snapshot)return known.Source;
                var source=new LiveStateSchedule(snapshot,options,bgs);
                schedule=(snapshot,source);
                return source;
            }
        }
    }
    /// <summary>The scheduled phases of a system's controller known only by its digest facts, from the undecorated schedule, with its live impact record. Empty for a pinned system or without a pack; opens no shard.</summary>
    internal IReadOnlyList<LiveStatePhase> ScheduledPhases(ulong address,NativeSystemController controller,long nowUnix)
    {
        if(controller.Faction.Length==0||Excluded?.Invoke(address)==true||Schedule is not {} source)return [];
        var faction=WithImpact(address,new EconomyFaction(controller.Faction,controller.State,MarketModel.NormalizeState(controller.State) is "" or "none"?[]:[controller.State]));
        return source.Phases(new SystemEconomy(address,"",[faction],faction,[]){PrimaryEconomy=controller.PrimaryEconomy},nowUnix);
    }
    internal ILiveStateSource? Source
    {
        get
        {
            if(snapshotUnix() is not long snapshot||snapshot<=0)return null;
            lock(gate)
            {
                if(current is {} known&&known.Snapshot==snapshot)return known.Source;
                var source=Factory?.Invoke(snapshot)??new LiveStateSchedule(snapshot,options,bgs);
                current=(snapshot,source);
                return source;
            }
        }
    }
    /// <summary>The system with its live states at now (unchanged for an excluded system, without a pack, or when already applied).</summary>
    internal SystemEconomy Apply(SystemEconomy system)=>Apply(system,clock());
    /// <summary>The system with its live states at <paramref name="nowUnix"/> (a caller that also takes the <see cref="Signature"/> passes one now to both).</summary>
    internal SystemEconomy Apply(SystemEconomy system,long nowUnix)
    {
        if(system.LiveStates||Excluded?.Invoke(system.Address)==true||Source is not {} source)return system;
        try
        {
            var applied=source.Apply(system,nowUnix);
            return ReferenceEquals(applied,system)?system:applied with{LiveStates=true};
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            lock(gate){if(reported)return system;reported=true;}
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","economy","live.states.failed","The live state schedule failed; the system is served without it.",exception:error);
            return system;
        }
    }
    /// <summary>
    /// The controlling faction's primary state at <paramref name="nowUnix"/> for a system known only by its digest row (controller name, captured
    /// primary state, primary economy): the same schedule key as the full system, so the galaxy map and the document agree. Unchanged without a
    /// schedule, for an excluded system or without a controller.
    /// </summary>
    internal string PrimaryState(ulong address,string controller,string state,string economy,long nowUnix)
    {
        if(controller.Length==0||Excluded?.Invoke(address)==true||Source is not {} source)return state;
        var code=MarketModel.NormalizeState(state);
        var faction=WithImpact(address,new EconomyFaction(controller,state,code is "" or "none"?[]:[state]));
        var system=new SystemEconomy(address,"",[faction],faction,[]){PrimaryEconomy=economy};
        try{return source.Apply(system,nowUnix).ControllingFaction?.State??state;}
        catch(Exception error)when(error is not OutOfMemoryException){return state;}
    }
    /// <summary>The scheduled states of a system's controlling faction known only by its digest facts (empty: no schedule, or an excluded system): the same key as the full system. Used by
    /// /economy near and the terminal's crisis list; opens no shard.</summary>
    internal IReadOnlyList<LiveStatePhase> ControllerPhases(ulong address,string controller,string state,string economy,long nowUnix)
    {
        if(controller.Length==0||Excluded?.Invoke(address)==true||Source is not {} source)return [];
        var faction=WithImpact(address,new EconomyFaction(controller,state,MarketModel.NormalizeState(state) is "" or "none"?[]:[state]));
        return source.Phases(new SystemEconomy(address,"",[faction],faction,[]){PrimaryEconomy=economy},nowUnix);
    }
    /// <summary>Whole days (at least 1) until the phase's last tick at this system.</summary>
    internal int DaysLeft(LiveStatePhase phase,ulong system,long nowUnix)=>Math.Max(1,(int)Math.Ceiling(Math.Max(0,BgsModel.TickUnix(system,phase.UntilTick,bgs)-nowUnix)/86400.0));
    /// <summary>The cache key of a built document of this system (0: no schedule).</summary>
    internal long Signature(ulong address)=>Signature(address,clock());
    internal long Signature(ulong address,long nowUnix)=>Excluded?.Invoke(address)==true||Source is not {} source?0:source.Signature(address,nowUnix);
}
