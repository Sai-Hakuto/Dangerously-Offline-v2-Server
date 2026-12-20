using System.Collections.Immutable;

namespace DangerouslyOffline.Core;

/// <summary>
/// Process-wide facts the scenario channel (<see cref="LocalScenarioAuthority"/>, primary session) needs from the missions session and the HTTP data routes,
/// keyed by the commander's native user id (the scenario authority's <c>user</c>, the account's <c>NativeUserId</c>). The same pattern as the ground and AX
/// zone runs (<see cref="NativeGroundZoneRuns.Shared"/>): the producers publish after their own work, the scenario steps read a snapshot without a lock.
/// <list type="bullet">
/// <item><see cref="PoiMissions"/>: the commander's accepted crash-site salvage jobs (80083 / 80084) whose SpawnPOI names a scenario definition, published by
/// the mission host after every committed mission call and at startup (NativeMissionHost, OfflineGameData). The POI salvage script binds its mission
/// from it (the RPC136 of a point of interest carries no mission overrides).</item>
/// <item><see cref="Uploaded"/>: missions whose data item left the backpack through PUT commander/inventory/uploaddata (the hack upload's safety net,
/// <see cref="ItemEncounterScript"/>): a per-user sequence number of the upload, never a time (the scenario script keeps its own clock).</item>
/// <item><see cref="AxKills"/>: a per-user, per-ship-type count of credited Thargoid kills (PUT npc/kill), for the hunt respawn of
/// <see cref="ThargoidSignalScript"/>.</item>
/// </list>
/// POLICY: a producer inside an HTTP transaction publishes before the commit (a rolled-back call can leave one count behind; its only effect is an early
/// respawn or an early upload completion, both bounded by the script's own checks). Bounded per user.
/// </summary>
internal sealed class NativeScenarioFeeds
{
    /// <summary>The process's feeds (production; tests construct their own).</summary>
    internal static readonly NativeScenarioFeeds Shared=new();
    internal const int MaximumPoiMissions=32,MaximumUploads=32;

    /// <summary>A crash-site job: its mission id, the scenario definition its SpawnPOI names, the item, quantity and mission type of its overrides, its
    /// target system and state.</summary>
    internal sealed record PoiMission(ulong Mission,string Definition,string Item,int Quantity,string MissionType,ulong System,uint State);

    private ImmutableDictionary<uint,ImmutableArray<PoiMission>> poi=ImmutableDictionary<uint,ImmutableArray<PoiMission>>.Empty;
    private ImmutableDictionary<(uint User,ulong Mission),long> uploads=ImmutableDictionary<(uint,ulong),long>.Empty;
    private ImmutableDictionary<(uint User,string Type),long> kills=ImmutableDictionary<(uint,string),long>.Empty;
    private long uploadSequence;
    private ImmutableHashSet<uint> aboard=ImmutableHashSet<uint>.Empty;
    private readonly Dictionary<uint,(ulong System,Dictionary<ulong,string> Groups)> zoneFactions=[];
    private readonly Dictionary<uint,CarrierCombatCover> cover=[];

    internal void PublishCover(uint user,CarrierCombatCover? presence)
    {
        if(user==0)return;
        lock(gate)
        {
            if(presence is {} snapshot)cover[user]=snapshot;
            else cover.Remove(user);
        }
    }
    internal bool HasCover(uint user,DangerouslyOffline.NativeFormat.Replication.ScenarioPose pose,long now)
    {
        lock(gate)return cover.TryGetValue(user,out var snapshot)&&snapshot.Present(pose,now);
    }

    // Only a superpower involved in this particular system's battle may supply the capital ship.
    internal void PublishZoneFactions(uint user,ulong system,IReadOnlyList<Economy.StarsystemFaction> factions)
    {
        if(user==0)return;
        var groups=new Dictionary<ulong,string>();
        foreach(var faction in factions)
        {
            if(faction.Allegiance=="Federation")groups[faction.Id]="Federation_CapitalShip";
            if(faction.Allegiance=="Empire")groups[faction.Id]="Empire_CapitalShip";
        }
        lock(gate)zoneFactions[user]=(system,groups);
    }
    internal string? CapitalGroup(uint user,ulong system,ulong faction)
    {
        lock(gate)return zoneFactions.TryGetValue(user,out var v)&&system==v.System?v.Groups.GetValueOrDefault(faction):null;
    }

    /// <summary>Publishes whether the commander rides a boarded Frontline dropship and is not on foot yet (the HTTP taxi routes, after their change):
    /// the ground zone's recorded start waits while it is true (<see cref="LocalScenarioAuthority"/>, official order set-down then zone).</summary>
    internal void PublishDropship(uint user,bool aboardNow)
    {
        if(user==0)return;
        lock(gate)aboard=aboardNow?aboard.Add(user):aboard.Remove(user);
    }
    /// <summary>The data host's settlement-approach transaction of a commander (<c>OfflineGameData.SettlementApproachAsync</c>,
    /// <see cref="NativeSettlementApproach"/>). Returns the unregistration.</summary>
    internal IDisposable RegisterApproach(uint user,Func<double,double,double,Task> learn)
    {
        lock(gate)approaches=approaches.SetItem(user,learn);
        return new Unregister(()=>{lock(gate){if(approaches.TryGetValue(user,out var known)&&known==learn)approaches=approaches.Remove(user);}});
    }
    private sealed class Unregister(Action action):IDisposable{private int done;public void Dispose(){if(Interlocked.Exchange(ref done,1)==0)action();}}
    private ImmutableDictionary<uint,Func<double,double,double,Task>> approaches=ImmutableDictionary<uint,Func<double,double,double,Task>>.Empty;
    /// <summary>The client reported a settlement's placed base origin (RPC5): the data host's transaction runs in the background (null: none registered).</summary>
    internal Task? SettlementApproach(uint user,double x,double y,double z)
    {
        if(!Volatile.Read(ref approaches).TryGetValue(user,out var learn))return null;
        return Task.Run(async()=>
        {
            try{await learn(x,y,z).ConfigureAwait(false);}
            catch(ObjectDisposedException){}
            catch(Exception error)
            {
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","data.authority","settlement.approach.failed","Settlement approach transaction failed.",exception:error);
            }
        });
    }
    /// <summary>Whether the commander is aboard a boarded dropship (false: unknown or not).</summary>
    internal bool AboardDropship(uint user)=>Volatile.Read(ref aboard).Contains(user);
    /// <summary>The flag of a commander save: a boarded dropship booking and no on-foot state.</summary>
    internal static bool Aboard(NativeCommanderSave save)=>save.TaxiBooking is {Dropship:true,Boarded:true}&&save.OnFoot is null;
    private readonly object gate=new();

    /// <summary>Replaces the commander's crash-site jobs (user 0: ignored).</summary>
    internal void PublishPoi(uint user,IEnumerable<PoiMission> missions)
    {
        if(user==0)return;
        var list=missions.Take(MaximumPoiMissions).ToImmutableArray();
        lock(gate)poi=list.IsEmpty?poi.Remove(user):poi.SetItem(user,list);
    }
    /// <summary>The commander's crash-site jobs (empty: none known).</summary>
    internal IReadOnlyList<PoiMission> PoiMissions(uint user)=>Volatile.Read(ref poi).TryGetValue(user,out var list)?list:[];

    /// <summary>Notes that <paramref name="mission"/>'s data item was uploaded (PUT uploaddata); returns its sequence number.</summary>
    internal long NoteUpload(uint user,ulong mission)
    {
        if(user==0||mission==0)return 0;
        lock(gate)
        {
            var sequence=++uploadSequence;
            var next=uploads.SetItem((user,mission),sequence);
            // Bounded: the oldest uploads of this user go first.
            var mine=next.Where(e=>e.Key.User==user).OrderBy(e=>e.Value).ToArray();
            foreach(var old in mine.Take(Math.Max(0,mine.Length-MaximumUploads)))next=next.Remove(old.Key);
            uploads=next;
            return sequence;
        }
    }
    /// <summary>A spawned mission target as the client named it (EVIDENCE ME_SpawnAssTarget: bag Strings 10 of the spawned object, the name the server
    /// puts into the hunt objective), with the name seed it was spawned from.</summary>
    internal readonly record struct Target(uint Seed,string Name,long Sequence);
    internal const int MaximumTargets=32,MaximumTargetName=64;
    private ImmutableDictionary<(uint User,ulong Mission),Target> targets=ImmutableDictionary<(uint,ulong),Target>.Empty;
    private long targetSequence;

    /// <summary>Notes the name of <paramref name="mission"/>'s spawned target for the terminal MISSIONS tab (owner 2026-11-21: "the game writes whom
    /// I hunt"). Keyed by commander and mission id (mission ids are per account); bounded per commander, oldest first. POLICY: process memory only (a
    /// restart forgets it until the next spawn report).</summary>
    internal void NoteTarget(uint user,ulong mission,uint? seed,string? decorated)
    {
        if(user==0||mission==0||seed is not {} s||TargetPlain(decorated) is not {} name)return;
        lock(gate)
        {
            var next=targets.SetItem((user,mission),new Target(s,name,++targetSequence));
            var mine=next.Where(e=>e.Key.User==user).OrderBy(e=>e.Value.Sequence).ToArray();
            foreach(var old in mine.Take(Math.Max(0,mine.Length-MaximumTargets)))next=next.Remove(old.Key);
            targets=next;
        }
    }
    /// <summary>The noted target name of <paramref name="mission"/>, only when it was spawned from <paramref name="seed"/> (a mission id reused after a
    /// save restore, or another mission's seed, never shows a stale name); null otherwise.</summary>
    internal string? TargetName(uint user,ulong mission,uint seed)=>
        Volatile.Read(ref targets).TryGetValue((user,mission),out var target)&&target.Seed==seed?target.Name:null;

    /// <summary>The plain name in <c>$npc_name_decorate:#name=First Last;</c> (or an undecorated name), or null for a token or an unsafe text.</summary>
    internal static string? TargetPlain(string? decorated)
    {
        if(string.IsNullOrWhiteSpace(decorated))return null;
        var text=decorated.Trim();
        var at=text.IndexOf("#name=",StringComparison.OrdinalIgnoreCase);
        if(at>=0)
        {
            text=text[(at+6)..];
            var end=text.IndexOf(';');
            if(end>=0)text=text[..end];
        }
        else if(text.StartsWith('$'))return null;
        text=text.Trim();
        return text.Length is >0 and <=MaximumTargetName&&text.All(c=>c>=' '&&c!='$'&&c!='<'&&c!='>'&&c!='{'&&c!='}')?text:null;
    }

    /// <summary>The sequence number of the last upload of <paramref name="mission"/> (0: none).</summary>
    internal long Uploaded(uint user,ulong mission)=>Volatile.Read(ref uploads).TryGetValue((user,mission),out var sequence)?sequence:0;

    /// <summary>Counts one credited Thargoid kill of <paramref name="type"/> (NativeAxBonds ship type: Cyclops, Basilisk, Medusa, Hydra, Scout, ...) by the kill's
    /// <paramref name="uid"/>: a retried npc/kill (the same uid, its first reply lost or its transaction rolled back and retried) counts once. Returns whether it counted.</summary>
    /// <param name="count">False: only the uid is kept (an unmapped prototype: the AX zone's own-kill check, no hunt count).</param>
    /// <param name="time">The kill's fTime: the same uid with another fTime is a later game session's kill (the uid counter restarts each session;
    /// NativeCombatServices.KillReplay already let it through), so it counts and replaces the old entry. 0 (unknown) matches any.</param>
    internal bool NoteAxKill(uint user,string type,ulong uid,bool count=true,long time=0)
    {
        if(user==0||type.Length is 0 or >32)return false;
        lock(gate)
        {
            var seen=killUids.GetValueOrDefault(user,ImmutableQueue<(ulong Uid,long Time)>.Empty);
            if(seen.Any(value=>value.Uid==uid&&(value.Time==0||time==0||value.Time==time)))return false;
            seen=ImmutableQueue.CreateRange(seen.Where(value=>value.Uid!=uid)).Enqueue((uid,time));
            if(seen.Count()>MaximumKillUids)seen=seen.Dequeue();
            killUids=killUids.SetItem(user,seen);
            if(count)kills=kills.SetItem((user,type),kills.GetValueOrDefault((user,type))+1);
            return true;
        }
    }
    internal const int MaximumKillUids=128;
    private ImmutableDictionary<uint,ImmutableQueue<(ulong Uid,long Time)>> killUids=ImmutableDictionary<uint,ImmutableQueue<(ulong Uid,long Time)>>.Empty;
    /// <summary>The credited Thargoid kills of <paramref name="type"/> so far (0: none).</summary>
    /// <summary>Whether <paramref name="uid"/> is one of the user's recent credited AX kill uids (the AX zone's own-kill check of a reported death).</summary>
    internal bool RecentAxKill(uint user,ulong uid){lock(gate){return killUids.TryGetValue(user,out var seen)&&seen.Any(value=>value.Uid==uid);}}
    internal long AxKills(uint user,string type)=>Volatile.Read(ref kills).GetValueOrDefault((user,type));
}
