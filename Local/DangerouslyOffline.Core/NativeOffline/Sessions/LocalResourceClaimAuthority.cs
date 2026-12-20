using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// Private allocation authority for ServerAdmin resource claims (RPC56 claim, RPC59 renew,
/// RPC60 release, RPC62 result). Policy measured on the official 334925 captures (5790 claims, 15 sessions):
/// every claimed family is granted while the live allocations of the SAME full resource name, owner and context
/// stay below the claim's own Maximum (the client-declared quota; 84.8% exact agreement, NPCConversation max 1 per
/// NPC owner); value = candidates[0]; renewals of the same allocation always answered (5344/5345, every ~60 s).
/// Official denials with nothing held (security/traffic populations shared with other players of the instance) are
/// not reproduced offline. No capture grants beyond Maximum in any family except DockingBays, and most
/// MaintainRandomShipPopulation_* claims are ~25 s re-polls made while Maximum is already held and renewed (official grants:
/// 51/560 MainSecurity, 52/534 SecondarySecurity, 281/983 AmbientTraffic; the replay grants more, never fewer), so raising
/// these quotas would diverge from the official server. DockingBays keeps distinct pads per station; AIFixedScenarioAmbientSpawner keeps the
/// observed re-arm delay (no official re-grant of the same scenario sooner than 183 s after a grant, 42 denials).
/// Leases expire unless renewed, release is idempotent. Each prepared batch works on a fork that is
/// adopted only when the batch commits, so rolled-back batches leave no allocation behind.
/// <para>Mission targets: a claim named &lt;spawn prefix&gt;&lt;digits&gt;&lt;name&gt; (captured "pirates10" + the generated NPC name) is granted
/// only while the commander holds a matching mission (<see cref="MissionTargetQuota"/>), at most one live allocation per target name and
/// no more target names than matching missions. Renewals are honoured while such a mission is active; afterwards they are denied and the
/// allocation dropped.</para>
/// </summary>
internal sealed class LocalResourceClaimAuthority
{
    // Outside the client-local no-lease range [2^32,2^33) and inside the 48-bit wire id domain.
    internal const ulong FirstAllocation=0x0000_0E00_0000_0001;
    internal const long LeaseMilliseconds=180_000;
    internal const long ScenarioRearmMilliseconds=180_000;
    internal const int MaximumLiveAllocations=4096;
    private readonly Dictionary<ulong,Allocation> live;
    private readonly Func<long> clock;
    private readonly Func<ulong> allocate;
    private readonly HashSet<ulong> issued;
    private readonly Dictionary<(string Resource,uint Context,ulong Owner),long> scenarioGrants;
    private readonly List<ClaimDecision> decisions=[];
    private const int MaximumIssuedAllocations=65536;
    // Direct codec/authority tests use a separate process-wide bounded source. The real host
    // injects its shared allocator, also used for management/controller/client object blocks.
    private static readonly NativeObjectIdAllocator isolatedIds=new(FirstAllocation-1);
    private sealed record Allocation(string Resource,uint Context,ulong Owner,uint Value,long Expires);
    /// <summary>One decision for the diagnostic log: family (never the full name), context, outcome, value, quota. No owner or entity.
    /// <see cref="Resource"/> is set only for the "other" family: the bounded spawner prefix of the name (<see cref="SafeResource"/>).</summary>
    internal readonly record struct ClaimDecision(string Kind,string Family,uint Context,bool Granted,uint Candidate,int Held,uint Maximum,string Reason,string? Resource=null);
    private readonly MissionTargetQuota? missionTargets;
    internal LocalResourceClaimAuthority(Func<long>? clock=null,Func<ulong>? allocate=null,MissionTargetQuota? missionTargets=null)
        :this([],[],[],clock??(()=>Environment.TickCount64),allocate??(()=>isolatedIds.AllocateBlock("isolated-resource-authority").Base),missionTargets){}
    private LocalResourceClaimAuthority(Dictionary<ulong,Allocation> live,HashSet<ulong> issued,Dictionary<(string,uint,ulong),long> scenarioGrants,Func<long> clock,Func<ulong> allocate,MissionTargetQuota? missionTargets)
    {this.live=live;this.issued=issued;this.scenarioGrants=scenarioGrants;this.clock=clock;this.allocate=allocate;this.missionTargets=missionTargets;}
    internal int LiveAllocations=>live.Count;
    internal LocalResourceClaimAuthority Fork()=>new(new(live),new(issued),new(scenarioGrants),clock,allocate,missionTargets);
    /// <summary>Decisions made on this instance since the last call (a committed fork's decisions are logged once).</summary>
    internal ClaimDecision[] TakeDecisions(){var result=decisions.ToArray();decisions.Clear();return result;}
    private const int MaximumPendingDecisions=1024;
    private void Record(ClaimDecision decision){if(decisions.Count>=MaximumPendingDecisions)decisions.RemoveAt(0);decisions.Add(decision);}
    /// <summary>The number of the commander's missions that may hold a target spawn with this prefix: for a new claim (renewal false) or to
    /// keep a live one (renewal true). 0 denies.</summary>
    internal delegate int MissionTargetQuota(string prefix,bool renewal);
    private const string TargetFamily="mission-target:";
    private static readonly System.Text.RegularExpressions.Regex TargetResource=new(@"^([a-z]{1,32})[0-9]{1,6}[A-Za-z][A-Za-z0-9 '.-]{0,95}\z",System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    /// <summary>The spawn prefix of a mission-target resource name, or null (captured "pirates10&lt;name&gt;" → "pirates").</summary>
    internal static string? TargetPrefix(string resource)=>TargetResource.Match(resource) is {Success:true} match
        &&NativeAssassinateFamily.SpawnPrefixes.Values.Contains(match.Groups[1].Value,StringComparer.Ordinal)?match.Groups[1].Value:null;

    /// <summary>Returns the allocation and value to report; entity zero denies.</summary>
    internal (ulong Entity,uint Value) Claim(EdServerResourceClaim claim,LocalScenarioAuthority? activeScene=null)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var now=clock();Expire(now);
        var family=string.IsNullOrEmpty(claim.Resource)?"invalid":TargetPrefix(claim.Resource) is not null?"mission-target":Family(claim.Resource);
        var first=claim.Candidates is {Count:>0}?claim.Candidates[0]:0;
        var shown=family=="other"?SafeResource(claim.Resource):null;
        (ulong,uint) Deny(string reason,int held=0){Record(new("claim",family,claim.Context,false,first,held,claim.Maximum,reason,shown));return (0,0);}
        if(claim.Candidates is null||claim.Candidates.Count is 0 or >EdServerResourceClaimCodec.MaximumCandidates
            ||claim.Minimum==0||claim.Minimum>claim.Maximum||claim.Maximum>EdServerResourceClaimCodec.MaximumCandidates
            ||string.IsNullOrEmpty(claim.Resource)||claim.Resource.Length>EdServerResourceClaimCodec.MaximumResourceBytes)return Deny("invalid");
        if(live.Count>=MaximumLiveAllocations||issued.Count>=MaximumIssuedAllocations||now>long.MaxValue-LeaseMilliseconds)return Deny("capacity");
        if(activeScene?.SpaceReplenishmentClosed(claim.Owner,family)==true)return Deny("conflict-finished");
        if(TargetPrefix(claim.Resource) is {} prefix)
        {
            var target=ClaimTarget(claim,prefix,now);
            Record(new("claim",family,claim.Context,target.Entity!=0,first,0,claim.Maximum,target.Entity!=0?"mission":"no-matching-mission"));
            return target;
        }
        var docking=family=="DockingBays";
        if(docking&&claim.Owner==0)return Deny("anonymous-pad");
        // Official quota key: full resource name (numbered spawners are independent), owner and context.
        // Physical docking pads remain exclusive across contexts at the same station.
        var resource=docking?family:claim.Resource;
        var held=live.Values.Where(item=>item.Resource==resource&&item.Owner==claim.Owner
            &&(docking||item.Context==claim.Context)).ToList();
        uint value;
        if(docking)
        {
            // A pad is held by at most one allocation per station.
            var taken=held.Select(item=>item.Value).ToHashSet();
            var free=claim.Candidates.Where(candidate=>!taken.Contains(candidate)).ToList();
            if(free.Count==0)return Deny("pads-taken",held.Count);
            value=free[0];
        }
        else
        {
            if(held.Count>=claim.Maximum)return Deny("quota",held.Count);
            if(family=="AIFixedScenarioAmbientSpawner"&&scenarioGrants.TryGetValue((resource,claim.Context,claim.Owner),out var granted)&&now-granted<ScenarioRearmMilliseconds)
                return Deny("scenario-rearm",held.Count);
            value=claim.Candidates[0];
        }
        ulong entity;
        try{entity=allocate();}catch(InvalidOperationException){return Deny("identity-exhausted",held.Count);}
        if(entity<NativeObjectIdAllocator.FirstReplicatedObjectBase||entity>=NativeObjectIdAllocator.ReservedStart||!issued.Add(entity))return Deny("identity-rejected",held.Count);
        live.Add(entity,new(resource,claim.Context,claim.Owner,value,now+LeaseMilliseconds));
        if(family=="AIFixedScenarioAmbientSpawner")
        {
            if(scenarioGrants.Count>=MaximumLiveAllocations)
                foreach(var key in scenarioGrants.Where(item=>now-item.Value>=ScenarioRearmMilliseconds).Select(item=>item.Key).ToList())scenarioGrants.Remove(key);
            if(scenarioGrants.Count<MaximumLiveAllocations)scenarioGrants[(resource,claim.Context,claim.Owner)]=now;
        }
        Record(new("claim",family,claim.Context,true,value,held.Count,claim.Maximum,"granted",shown));
        return (entity,value);
    }
    /// <summary>
    /// A mission-target claim: one live allocation per target name and owner context family, and no more target names than the commander's
    /// matching missions (captured: denied ×9 in supercruise, granted once in the mission scenario, renewed after the kill, then released).
    /// </summary>
    private (ulong Entity,uint Value) ClaimTarget(EdServerResourceClaim claim,string prefix,long now)
    {
        var quota=missionTargets?.Invoke(prefix,false)??0;
        if(quota<=0)return (0,0);
        var key=TargetFamily+prefix+":"+claim.Resource;
        var held=live.Values.Where(item=>item.Resource.StartsWith(TargetFamily+prefix+":",StringComparison.Ordinal)).ToList();
        if(held.Any(item=>item.Resource==key)||held.Select(item=>item.Resource).Distinct(StringComparer.Ordinal).Count()>=quota)return (0,0);
        ulong entity;
        try{entity=allocate();}catch(InvalidOperationException){return (0,0);}
        if(entity<NativeObjectIdAllocator.FirstReplicatedObjectBase||entity>=NativeObjectIdAllocator.ReservedStart||!issued.Add(entity))return (0,0);
        live.Add(entity,new(key,claim.Context,claim.Owner,claim.Candidates[0],now+LeaseMilliseconds));
        return (entity,claim.Candidates[0]);
    }
    /// <summary>Renews a live allocation with the same identity; anything else is denied. A mission-target allocation is renewed only while
    /// a matching mission is active, and dropped otherwise.</summary>
    internal (ulong Entity,uint Value) Renew(ulong entity,LocalScenarioAuthority? activeScene=null)
    {
        var now=clock();Expire(now);
        if(!live.TryGetValue(entity,out var allocation)){Record(new("renew","unknown",0,false,0,0,0,"unknown-allocation"));return (0,0);}
        var family=FamilyOf(allocation.Resource);
        if(activeScene?.SpaceReplenishmentClosed(allocation.Owner,family)==true)
        {
            live.Remove(entity);
            Record(new("renew",family,allocation.Context,false,allocation.Value,0,0,"conflict-finished"));
            return (0,0);
        }
        if(allocation.Resource.StartsWith(TargetFamily,StringComparison.Ordinal))
        {
            var prefix=allocation.Resource[TargetFamily.Length..allocation.Resource.IndexOf(':',TargetFamily.Length)];
            // New claims are bounded by the missions before the kill; a renewal needs any active matching mission (captured: renewed after the kill).
            if((missionTargets?.Invoke(prefix,true)??0)<=0){live.Remove(entity);Record(new("renew",family,allocation.Context,false,allocation.Value,0,0,"no-matching-mission"));return (0,0);}
        }
        live[entity]=allocation with{Expires=now+LeaseMilliseconds};
        Record(new("renew",family,allocation.Context,true,allocation.Value,0,0,"renewed",ShownOf(allocation.Resource)));
        return (entity,allocation.Value);
    }
    /// <summary>The market owning a live DockingBays allocation; null for any other or unknown allocation.</summary>
    internal ulong? DockingOwner(ulong entity)=>live.TryGetValue(entity,out var allocation)&&allocation.Resource=="DockingBays"?allocation.Owner:null;
    /// <summary>Idempotent: releasing an unknown or expired allocation changes nothing.</summary>
    internal void Release(ulong entity)
    {
        var known=live.Remove(entity,out var allocation);
        Record(new("release",known?FamilyOf(allocation!.Resource):"unknown",known?allocation!.Context:0,known,0,0,0,known?"released":"unknown-allocation",
            known?ShownOf(allocation!.Resource):null));
    }
    private void Expire(long now)
    {
        foreach(var entity in live.Where(item=>item.Value.Expires<=now).Select(item=>item.Key).ToList())live.Remove(entity);
    }
    // Numbered variants (AmbientTraffic_3, NonAnarchy_Traders_1, AIFixedScenarioAmbientSpawner_0_2) map to their family (logging only; quotas key on the full name).
    internal static string BaseName(string resource)
    {
        var end=resource.Length;
        while(end>0&&(char.IsAsciiDigit(resource[end-1])||resource[end-1]=='_'))end--;
        return end==0?resource:resource[..end];
    }
    // Families seen in the official captures; anything else is logged as "other" plus its SafeResource prefix, so a generated name never reaches the log.
    private static readonly HashSet<string> KnownFamilies=new(StringComparer.Ordinal)
    {
        "AIAmbientSpawner","AIAmbientSpawner_Chaser","AIFixedScenarioAmbientSpawner","AIPlanetAmbientSpawner","AmbientAI","BoomTraders",
        "CruiseLiner","DockingBays","FamineSmugglers","MaintainCanisters","MaintainNavBeacon","MaintainWrecks",
        "MaintainRandomShipPopulation_AmbientTraffic","MaintainRandomShipPopulation_MainSecurity","MaintainRandomShipPopulation_PowerSecurity",
        "MaintainRandomShipPopulation_SecondarySecurity","Massacre_PirateMedium_Maint","MediumCitizen","MinersAnarchyType","MinersLowType",
        "NPCConversation","NonAnarchy_BountyHunter","NonAnarchy_Pirates","NonAnarchy_Police","NonAnarchy_Smugglers","NonAnarchy_Traders",
        "PiracyTarget_Large","PiratesAnarchyType","PiratesHighType","PiratesLowType","Powers_Trader_Convoy","ScenarioCreator_InitalSpawns",
        // "Scout1": the Thargoid spawn the client claimed at a natural non-human signal (official capture 2026-11-17, docs/MISSIONS-LIBRARY-AUDIT.md section 3).
        "Scout",
        "SysAuthority1EA","TeamA","TeamB","TraderConvoy",
    };
    /// <summary>The loggable family of a resource name: its numbered base when that is an observed family, otherwise "other".</summary>
    internal static string Family(string resource){var name=BaseName(resource);return KnownFamilies.Contains(name)?name:"other";}
    private static string FamilyOf(string stored)=>stored.StartsWith(TargetFamily,StringComparison.Ordinal)?"mission-target":Family(stored);
    private static string? ShownOf(string stored)=>FamilyOf(stored)=="other"?SafeResource(stored):null;
    internal const int MaximumShownResource=48;
    /// <summary>
    /// The loggable part of an unlisted ("other") resource name, so an unknown spawner (e.g. a POI or beacon structure) can be identified:
    /// the leading run of ASCII letters and '_' up to the first digit, space or other character, at most <see cref="MaximumShownResource"/>
    /// characters. Spawner names are content identifiers, but a generated NPC name may follow the numbered prefix
    /// ("Mission_Pirate_5&lt;name&gt;" → "Mission_Pirate_"), so nothing after the first non-letter is ever shown.
    /// </summary>
    internal static string SafeResource(string resource)
    {
        var end=0;
        while(end<resource.Length&&end<MaximumShownResource&&(char.IsAsciiLetter(resource[end])||resource[end]=='_'))end++;
        return end==0?"(unnamed)":resource[..end];
    }
}
