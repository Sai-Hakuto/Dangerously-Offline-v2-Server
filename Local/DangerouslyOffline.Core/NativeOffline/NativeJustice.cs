using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace DangerouslyOffline.Core;

/// <summary>
/// Host switches read from server.json <c>online.justice</c> (FRONTIER-JUSTICE-DESIGN.md), described in <see cref="Settings.GameSettingsRegistry"/> (same reason as
/// <see cref="Economy.EconomySettings"/>).
/// An absent block or member keeps the default.
/// </summary>
/// <param name="MisfireZeroFine">Off (default): a civil crime (a misfire or doubtful assault, a fine moved to the ledger, an unknown type) is
/// answered with the empty reply (<c>&lt;type&gt;&lt;/type&gt;</c>, L3). On: it is answered with a fine of value 0 (punishType 2, misdemeanour; L2),
/// for the case the live check shows the client still flags the commander Wanted after an empty reply. The ledger is identical in both modes.</param>
/// <param name="HarassmentEnabled">On (default): the harassment rule of design 5.1 (the next event after the 3rd counted doubtful or attack
/// incident against one victim in 24 h played is an attack). Off: harassment never escalates.</param>
/// <param name="Summons">Off (default): slice 4 does nothing; overdue offence claims behave as in slice 2 (late fee, written off at the statute), and
/// switching it off releases every summons and refusal (<see cref="NativeJusticeSummons.Release"/>). On (<c>online.justice.summons</c>): an overdue
/// offence claim summons the commander (a server-assigned mission at the claimant's station, <see cref="NativeJusticeSummons"/>), and abandoning or
/// outliving it is a refusal (game bounty row, Hostile, ports closed).</param>
/// <param name="Crime2Prison">On (default; <c>online.justice.crime2Prison</c>): a 337337 commander's ship death with a confirmed crime record in the
/// death system (or held by the killer's faction) resurrects at the detention berth for rebuy plus crime debt (4.5 prison, docs/v2
/// LAW-AND-DISORDER-RULES.md section 10, <see cref="NativeCombatServices.Crime2Prison"/>); when that cannot complete, the normal rebuy is kept.
/// Off: every 337337 ship death resurrects by the normal rebuy. Legacy 334925 commanders are never affected.</param>
/// <param name="Crime2PrisonLoan">On (default; <c>online.justice.crime2PrisonLoan</c>): a prison the commander cannot pay is covered by a loan of up to
/// 10,000,000 cr through the bank's loan machinery (<see cref="NativeBankLoans.TakePrisonLoan"/>). For a death prison it acts only while
/// <paramref name="Crime2Prison"/> is on; a surrender (crime2/surrender, <see cref="NativeCrime2Services.SurrenderLoan"/>) uses it whatever
/// <paramref name="Crime2Prison"/> says. Off: an unaffordable prison keeps the normal rebuy and the crime record stays; an unaffordable surrender is refused (409).</param>
public sealed record JusticeSettings(bool MisfireZeroFine=false,bool HarassmentEnabled=true,bool Summons=false,bool Crime2Prison=true,bool Crime2PrisonLoan=true);

/// <summary>
/// The tunables of FRONTIER-JUSTICE-DESIGN.md section 9.3 that slices 1 and 2 use, in one place. Every value is POLICY. Played durations are seconds
/// of Exploration/Time_Played (NativeNotoriety.Played).
/// </summary>
internal static class NativeJusticePolicy
{
    /// <summary>Events of one key join one incident while each is at most this many seconds after the previous one (same clock). Also the window in
    /// which a non-assault civil event (a fine, a stray shot in a no-fire zone) joins the open claim of the same crime (server UTC).</summary>
    internal const long IncidentGapSeconds=300;
    /// <summary>A credited kill or a crime without recordFactionId at most this many seconds before an event gives it combat context.</summary>
    internal const long CombatLookbackSeconds=180;
    /// <summary>Events an incident may hold before sustained fire is an attack, out of combat (L) and in combat context (Lc).</summary>
    internal const int MisfireEventLimit=3,MisfireEventLimitCombat=8;
    /// <summary>The span (first to last event) from which fire is sustained (attack above the limit, doubtful out of combat).</summary>
    internal const long SustainedMinSpanSeconds=20;
    /// <summary>Harassment (design 5.1): a doubtful incident needs at least this many events; this many counted D or A incidents against one victim
    /// within the played window, their starts at least the gap apart (on the incident's own clock), make the next event an attack.</summary>
    internal const int HarassmentMinEvents=2,HarassmentIncidents=3;
    internal const long HarassmentWindowPlayed=24*3600,HarassmentGapSeconds=600;
    /// <summary>How long incident marks are kept (harassment now, the T4 Hostile count of slice 5 later).</summary>
    internal const long HistoryWindowPlayed=7*24*3600;
    /// <summary>Claim per misfire or doubtful event, and its cap per incident (credits, before the government factor). A stray shot in a no-fire
    /// zone is the captured fine (50) per event under the same cap.</summary>
    internal const long MisfireClaimPerEvent=100,MisfireClaimCap=500,NoFireZoneClaimPerEvent=50;
    /// <summary>The againstAuthority multiplier of M and D claims (design 3.2). The government table's "x3 Dictatorship" and "x2 Prison colony" are
    /// the products of this and their money factor (1.5 x 2, 1.0 x 2), so it is applied once.</summary>
    internal const int AgainstAuthorityFactor=2;
    /// <summary>PF Mutual (design 3.3): misfire events in combat context it pays per rolling window of played time.</summary>
    internal const int InsuredEventsPer24h=20;
    internal const long InsuranceWindowPlayed=24*3600;
    /// <summary>Played seconds until a claim is due: M and D are written off at their due mark; O takes one late fee at its due mark.</summary>
    internal const long MisfireDuePlayed=10*60*60,OffenceDuePlayed=5*60*60;
    /// <summary>An offence claim is written off this many played seconds after it opened, unless an active summons holds it (slice 4).</summary>
    internal const long OffenceStatutePlayed=40*60*60;
    /// <summary>Slice 4 (design 6.1, 6.2): a summons runs this many played seconds from the first time the client is served its mission (5 h under a
    /// Dictatorship or a Prison colony, design 4.1); at most this many are active at once, one per claimant, each holding at most this many claims.
    /// Closed summons rows are kept up to the row bound (the oldest closed row is evicted first).</summary>
    internal const long SummonsDurationPlayed=10*60*60,SummonsDurationStrictPlayed=5*60*60;
    internal const int MaximumSummons=3,MaximumSummonsClaims=16,MaximumSummonsRows=32;
    /// <summary>Settling in person (the turn-in at the court) adds this flat reputation to the claimant ("for responsibility"; no multipliers).</summary>
    internal const double SummonsRep=3;
    /// <summary>A refusal hands the debt plus this surcharge (percent) to the game as a bounty row of the jurisdiction (design 6.1, T1).</summary>
    internal const int RefusalSurchargePercent=50;
    /// <summary>Bail (design 6.2): this percent of the debt ends the summons; the rest is due again this many played seconds later, once per claim.</summary>
    internal const int BailPercent=25;
    internal const long BailDuePlayed=10*60*60;
    /// <summary>T4 (design 6.4): a refusal sets the claimant's reputation to this; clearing the refusal returns it to min(prior, the ceiling).</summary>
    internal const double HostileReputation=-100,HostileRestoreCeiling=-35;
    /// <summary>Pursuit levels (design 6.3): P2 after this long active or from this debt, P3 from this debt; a debt below the P1 cap stays P1.</summary>
    internal const long PursuitP2Played=5*60*60,PursuitP2Owed=20_000,PursuitP3Owed=100_000,PursuitP1Cap=5_000;
    /// <summary>The one late fee of an overdue offence claim, percent of what is still owed.</summary>
    internal const int OffenceLateFeePercent=10;
    /// <summary>/justice convert (design 9.2): game bounty rows with no murder, no fines and at most this value become one misfire claim each.</summary>
    internal const long ConvertMaximumValue=1200,ConvertClaim=100;
    /// <summary>Ledger bounds (checked by <see cref="NativeJustice.Valid"/> at load and kept by every write).</summary>
    internal const int MaximumClaims=256,MaximumIncidents=64,MaximumRecentCivil=NativeCombatServices.MaximumRecent,MaximumNameChars=128,
        MaximumHistory=128,MaximumInsured=64,MaximumPayments=128,MaximumWaivers=64,MaximumGovernmentChars=32,MaximumFactorPercent=1000;
    /// <summary>Rows listed by /account (the rest are counted).</summary>
    internal const int MaximumAccountRows=20;
}

/// <summary>
/// Frontier justice, slices 1 and 2 (testing_tools/living-world/backend/FRONTIER-JUSTICE-DESIGN.md section 10, COMBAT-ROUTES.md section 4f).
/// <para>Slice 1: an <c>assault</c> recorded against a resolved jurisdiction is classified per incident (victim faction or power, system) as a
/// misfire (M), doubtful (D) or attack (A) by rule 5.1. M and D are civil: the reply carries no bounty and the event becomes a claim in
/// <see cref="NativeJusticeLedger"/>; A keeps the existing bounty path unchanged.</para>
/// <para>Slice 2: the fines move to the ledger as offence (O) claims, <c>fireInNoFireZone</c> and unknown types become M claims (all with the empty
/// reply); amounts take the claimant's government factor; PF Mutual covers combat misfires; deadlines write claims off or add the late fee
/// (<see cref="Sweep"/>); harassment escalates repeated doubtful incidents; payment and disputes are <see cref="NativeJusticeActions"/>.</para>
/// Everything here is POLICY.
/// </summary>
internal static class NativeJustice
{
    internal const string Misfire="M",Doubtful="D",Offence="O",Attack="A";
    internal const string Open="open",Paid="paid",Covered="covered",WrittenOff="writtenOff",Disputed="disputed",Waived="waived";
    /// <summary>Slice 4: the claim was refused (its summons abandoned or outlived) and handed to the game as a bounty row.</summary>
    internal const string Refused="refused";
    private static readonly string[] Statuses=[Open,Paid,Covered,WrittenOff,Disputed,Waived,Refused];
    /// <summary>The government codes the appeal and money rules know (StarsystemDocumentBuilder.Government; "prison" is a prison colony).</summary>
    internal static readonly string[] Governments=["anarchy","corporate","democracy","dictatorship","feudal","patronage","theocracy","cooperative","communism",
        "confederacy","prisoncolony"];

    /// <summary>The event clock: the client's fTime when it sent one, else server UTC (the two are never compared with each other).</summary>
    internal static (long Time,bool Server) EventTime(long fTime,long now)=>fTime>0?(fTime,false):(now,true);
    /// <summary>True when <paramref name="time"/> is at most <paramref name="window"/> seconds after <paramref name="reference"/> on the same clock.
    /// A negative delta (a client clock reset) is outside every window.</summary>
    internal static bool Within(long reference,bool referenceServer,long time,bool server,long window)=>referenceServer==server&&time>=reference&&time-reference<=window;

    /// <summary>
    /// Pure rule 5.1: joins the event to <paramref name="incident"/> (the stored incident of the same key) or starts a new one, and classifies the
    /// event. Context and attack are sticky per incident: once any event had combat context the incident keeps it, and once an event crossed the
    /// limit every later event of the incident is an attack. <paramref name="harassed"/> (the victim's counted incidents reached the harassment
    /// limit) makes the event an attack unless the incident has combat context (POLICY: a combat event is never escalated by harassment). The
    /// incident's Class is the worst so far.
    /// </summary>
    internal static (string Class,NativeIncident Incident) Classify(NativeIncident? incident,ulong victim,ulong system,long time,bool server,bool context,long played,
        bool harassed=false)
    {
        var joined=incident is {} known&&Within(known.LastTime,known.ServerClock,time,server,NativeJusticePolicy.IncidentGapSeconds);
        var next=joined?Copy(incident!):new NativeIncident{VictimId=victim,System=system,FirstTime=time,LastTime=time,ServerClock=server,StartedPlayed=played,Class=Misfire};
        if(joined){next.LastTime=Math.Max(next.LastTime,time);next.FirstTime=Math.Min(next.FirstTime,time);}
        next.Events=joined?Math.Min(int.MaxValue-1,next.Events+1):1;next.Context|=context;
        var span=next.LastTime-next.FirstTime;var limit=next.Context?NativeJusticePolicy.MisfireEventLimitCombat:NativeJusticePolicy.MisfireEventLimit;
        var sustained=span>=NativeJusticePolicy.SustainedMinSpanSeconds;
        var verdict=joined&&next.Class==Attack||next.Events>limit&&sustained||harassed&&!next.Context?Attack
            :!next.Context&&next.Events>=NativeJusticePolicy.HarassmentMinEvents&&sustained?Doubtful:Misfire;
        next.Class=Rank(verdict)>Rank(next.Class)?verdict:next.Class;
        return (verdict,next);
    }
    private static int Rank(string type)=>type switch{Attack=>2,Doubtful=>1,_=>0};

    /// <summary>
    /// The harassment count (design 5.1): the victim's D and A incidents without combat context that started within the played window, counted
    /// greedily so that each counted start is at least the gap after the previous counted one (on the incidents' own clock when both share it,
    /// else on played time). Pure.
    /// </summary>
    internal static int HarassmentCount(IEnumerable<NativeIncidentMark> history,ulong victim,long played)
    {
        var count=0;NativeIncidentMark? last=null;
        foreach(var mark in history.Where(value=>value.VictimId==victim&&!value.Context&&value.Class is Doubtful or Attack
            &&played-value.StartedPlayed<=NativeJusticePolicy.HarassmentWindowPlayed).OrderBy(value=>value.StartedPlayed).ThenBy(value=>value.FirstTime))
        {
            var apart=last is null||(last.ServerClock==mark.ServerClock?mark.FirstTime-last.FirstTime:mark.StartedPlayed-last.StartedPlayed)>=NativeJusticePolicy.HarassmentGapSeconds;
            if(apart){count++;last=mark;}
        }
        return count;
    }

    /// <summary>The outcome of one new civil-ledger event: its class, the ledger to store, and what the log line reports.</summary>
    internal sealed record Assessment(string Class,NativeJusticeLedger Next,int Events,long Span,bool Context,string ContextSource,bool Server,string Claim,
        string CrimeType="assault",string Government="unknown")
    {
        internal bool Civil=>Class!=Attack;
    }

    /// <summary>The combat context at one event (rule 5.1) and its source token: recent-combat, war, ax or none.</summary>
    private static string ContextSource(NativeJusticeLedger ledger,INativeFactionDirectory factions,ulong system,long time,bool server,Func<ulong,bool>? axEncounter)=>
        ledger.LastCombatTime is {} last&&Within(last,ledger.LastCombatServerClock,time,server,NativeJusticePolicy.CombatLookbackSeconds)?"recent-combat"
        :factions.Factions(system)?.Any(faction=>faction.States.Any(state=>state is "war" or "civilwar"))==true?"war"
        :axEncounter?.Invoke(system)==true?"ax":"none";

    /// <summary>
    /// Classifies one new assault (a uid not seen before) against a resolved jurisdiction and builds the ledger that records it. Pure with
    /// respect to <paramref name="account"/>: the caller stores <see cref="Assessment.Next"/> after every refusal check has passed. A claim the
    /// full ledger cannot hold is dropped (logged), never refused: a misfire is never answered 409 (Principle #1).
    /// </summary>
    internal static Assessment Assess(AccountState account,INativeFactionDirectory factions,ulong system,ulong victim,ulong jurisdiction,string uid,long fTime,
        long now,bool againstAuthority,Func<ulong,bool>? axEncounter,bool harassment=true)
    {
        var played=NativeNotoriety.Played(account);var next=Clone(account.NativeJustice??new());
        Sweep(next,played,now);
        var (time,server)=EventTime(fTime,now);
        var source=ContextSource(next,factions,system,time,server,axEncounter);
        var claimant=victim!=0?victim:jurisdiction;
        var known=next.Incidents.FirstOrDefault(value=>value.VictimId==claimant&&value.System==system);
        // Harassment escalates the next incident, not the one the event joins: the joined incident's own mark is not counted (POLICY, the
        // generous reading of design 5.1 "the next event after the 3rd doubtful incident").
        var joins=known is not null&&Within(known.LastTime,known.ServerClock,time,server,NativeJusticePolicy.IncidentGapSeconds);
        var harassed=harassment&&HarassmentCount(joins?next.History.Where(mark=>!SameIncident(mark,known!)):next.History,claimant,played)>=NativeJusticePolicy.HarassmentIncidents;
        var (type,incident)=Classify(known,claimant,system,time,server,source!="none",played,harassed);
        if(source=="none"&&incident.Context)source="incident";
        var government=GovernmentOf(factions,system,claimant);var outcome="none";
        if(type!=Attack)
        {
            // A claim that was paid, waived, written off or disputed, or that has a queued payment, is final: a later event of the same incident opens
            // a new claim instead of extending it (extending would bill nothing on a closed claim, erase a dispute's reduction or grow a queued payment).
            var claim=incident.ClaimId!=0?next.Claims.FirstOrDefault(value=>value.Id==incident.ClaimId&&Extendable(next,value)):null;
            if(claim is null)
            {
                if(government=="anarchy"){incident.ClaimId=0;outcome="anarchy";}
                else if(OpenClaim(next,played,now,Misfire,claimant,ClaimantName(factions,system,claimant),jurisdiction,system,"assault",government,againstAuthority,incident.Context) is {} opened)
                {claim=opened;incident.ClaimId=claim.Id;outcome="opened";}
                else{incident.ClaimId=0;outcome="dropped";}
            }
            else outcome="extended";
            if(claim is not null)
            {
                if(type==Doubtful)claim.Class=Doubtful;
                AddMisfireEvent(next,claim,played,now,incident.Context,againstAuthority);
            }
        }
        // Incident marks (harassment, later T4): an incident is marked when it first becomes D or A; the mark follows its class, events and context.
        if(incident.Class is Doubtful or Attack)Mark(next,incident);
        next.Incidents.RemoveAll(value=>value.VictimId==claimant&&value.System==system);
        next.Incidents.Add(incident);
        if(next.Incidents.Count>NativeJusticePolicy.MaximumIncidents)next.Incidents.RemoveRange(0,next.Incidents.Count-NativeJusticePolicy.MaximumIncidents);
        if(type!=Attack)Remember(next,uid);
        return new(type,next,incident.Events,incident.LastTime-incident.FirstTime,incident.Context,source,server,outcome,"assault",GovernmentToken(government));
    }

    /// <summary>
    /// Records one new non-assault crime against a resolved jurisdiction in the ledger (slice 2): a fine of the captured list (<see cref="NativeCombatServices.CrimeIsFine"/>)
    /// is an offence (O) claim of the captured amount, owed to the jurisdiction; <c>fireInNoFireZone</c> and every unknown type are misfire (M) claims
    /// (50 per stray shot, else 100 per event, capped at 500), owed to the victim when the request names one, else to the jurisdiction. Events of the
    /// same claimant, system and crime within <see cref="NativeJusticePolicy.IncidentGapSeconds"/> (server UTC) join one open claim. These events never
    /// join the assault incidents, so they can never push an assault past the misfire limit. Pure with respect to <paramref name="account"/>.
    /// </summary>
    internal static Assessment Record(AccountState account,INativeFactionDirectory factions,ulong system,ulong victim,ulong jurisdiction,string crime,long quantity,
        string uid,long fTime,long now,bool againstAuthority,Func<ulong,bool>? axEncounter)
    {
        var played=NativeNotoriety.Played(account);var next=Clone(account.NativeJustice??new());
        Sweep(next,played,now);
        var (time,server)=EventTime(fTime,now);
        var offence=NativeCombatServices.CrimeIsFine(crime)&&crime!="fireInNoFireZone";
        var type=offence?Offence:Misfire;
        var claimant=offence||victim==0?jurisdiction:victim;
        var source=ContextSource(next,factions,system,time,server,axEncounter);var context=source!="none";
        var government=GovernmentOf(factions,system,claimant);string outcome;
        var crimeType=crime.Length<=64?crime:crime[..64];
        if(government=="anarchy")outcome="anarchy";
        else
        {
            var claim=next.Claims.LastOrDefault(value=>value.ClaimantId==claimant&&value.System==system&&value.CrimeType==crimeType&&value.Class==type&&Extendable(next,value)
                &&now>=value.UpdatedUtc&&now-value.UpdatedUtc<=NativeJusticePolicy.IncidentGapSeconds);
            outcome=claim is null?"opened":"extended";
            claim??=OpenClaim(next,played,now,type,claimant,ClaimantName(factions,system,claimant),jurisdiction,system,crimeType,government,againstAuthority,context);
            // Bounds (design 9.1): with every row open, a new O claim merges into the claimant's newest open offence claim; a new M claim is dropped.
            if(claim is null&&offence){claim=next.Claims.LastOrDefault(value=>value.ClaimantId==claimant&&value.Class==Offence&&Extendable(next,value));outcome=claim is null?"dropped":"merged";}
            if(claim is null)outcome="dropped";
            else if(offence)
            {
                var amount=Scale(checked(NativeCombatServices.CrimeBounty(crime)*quantity),claim.FactorPercent);
                claim.Events=Math.Min(NativeCombatServices.MaximumQuantity,claim.Events+1);
                claim.Principal=Math.Min(NativeStationModel.MaximumCredits,checked(claim.Principal+amount));
                claim.Context|=context;claim.AgainstAuthority|=againstAuthority;claim.UpdatedUtc=now;Settle(claim,now);
            }
            else AddMisfireEvent(next,claim,played,now,context,againstAuthority);
        }
        Remember(next,uid);
        return new(type,next,1,0,context,source,server,outcome,offence?crimeType:NativeCombatServices.CrimeIsFine(crime)?crimeType:"unknown",GovernmentToken(government));
    }

    /// <summary>A claim new events may extend: open or covered (PF Mutual pays automatically), undisputed, and without a queued payment.</summary>
    private static bool Extendable(NativeJusticeLedger ledger,NativeClaim claim)=>claim.Status is Open or Covered&&!claim.Disputed&&!Queued(ledger,claim.Id);
    internal static bool Queued(NativeJusticeLedger ledger,ulong claim)=>ledger.PendingPayments.Any(value=>value.ClaimId==claim);

    /// <summary>Opens a claim (the bounds of design 9.1: the oldest closed claim is evicted first; with every row open, null).</summary>
    private static NativeClaim? OpenClaim(NativeJusticeLedger ledger,long played,long now,string type,ulong claimant,string name,ulong jurisdiction,ulong system,
        string crime,string? government,bool againstAuthority,bool context)
    {
        if(ledger.Claims.Count>=NativeJusticePolicy.MaximumClaims)
        {
            var evict=ledger.Claims.FindIndex(value=>value.Status is not(Open)&&!Queued(ledger,value.Id)&&!NativeJusticeSummons.Pinned(ledger,value.Id));
            if(evict<0)return null;
            ledger.Claims.RemoveAt(evict);
        }
        ledger.Sequence=checked(ledger.Sequence+1);
        var claim=new NativeClaim{Id=ledger.Sequence,Class=type,ClaimantId=claimant,ClaimantName=name,JurisdictionId=jurisdiction,System=system,CrimeType=crime,
            Context=context,AgainstAuthority=againstAuthority,OpenedPlayed=played,OpenedUtc=now,UpdatedUtc=now,Status=Open,Government=government,
            DuePlayed=checked(played+(type==Offence?NativeJusticePolicy.OffenceDuePlayed:NativeJusticePolicy.MisfireDuePlayed)),
            FactorPercent=FactorPercent(government,type,type!=Offence&&againstAuthority)};
        ledger.Claims.Add(claim);
        return claim;
    }

    /// <summary>
    /// One M or D event on <paramref name="claim"/>: the principal is the events times the per-event amount, capped, times the claim's factor. PF
    /// Mutual (design 3.3) pays the increase of an M claim in combat context while fewer than 20 events were insured in the last 24 h played; an
    /// event past the cap raises nothing and uses no insured event. A D claim is never insured.
    /// </summary>
    private static void AddMisfireEvent(NativeJusticeLedger ledger,NativeClaim claim,long played,long now,bool context,bool againstAuthority)
    {
        var before=claim.Principal;
        claim.Events=Math.Min(NativeCombatServices.MaximumQuantity,claim.Events+1);
        var perEvent=claim.CrimeType=="fireInNoFireZone"?NativeJusticePolicy.NoFireZoneClaimPerEvent:NativeJusticePolicy.MisfireClaimPerEvent;
        claim.Principal=Math.Max(before,Scale(Math.Min(NativeJusticePolicy.MisfireClaimCap,checked(claim.Events*perEvent)),claim.FactorPercent));
        claim.Context|=context;claim.AgainstAuthority|=againstAuthority;claim.UpdatedUtc=now;
        var increase=claim.Principal-before;
        if(increase>0&&context&&claim.Class==Misfire&&InsuredUsed(ledger,played)<NativeJusticePolicy.InsuredEventsPer24h)
        {
            ledger.InsuredEvents.Add(played);
            if(ledger.InsuredEvents.Count>NativeJusticePolicy.MaximumInsured)ledger.InsuredEvents.RemoveRange(0,ledger.InsuredEvents.Count-NativeJusticePolicy.MaximumInsured);
            claim.InsurerShare=Math.Min(claim.Principal,checked(claim.InsurerShare+increase));
        }
        Settle(claim,now);
    }
    /// <summary>PF Mutual events used in the rolling window of played time (shown by /account as n/20).</summary>
    internal static int InsuredUsed(NativeJusticeLedger ledger,long played)=>ledger.InsuredEvents.Count(value=>value<=played&&played-value<NativeJusticePolicy.InsuranceWindowPlayed);

    /// <summary>Open or covered by what is owed: an open claim PF Mutual has paid in full is "covered" (closed); a covered claim an uninsured event
    /// raised again is open.</summary>
    private static void Settle(NativeClaim claim,long now)
    {
        if(claim.Status is not(Open or Covered))return;
        var covered=claim.InsurerShare>0&&Owed(claim,ignoreStatus:true)==0;
        if(covered&&claim.Status==Open){claim.Status=Covered;claim.ClosedUtc=now;}
        else if(!covered&&claim.Status==Covered){claim.Status=Open;claim.ClosedUtc=null;}
    }

    /// <summary>What the commander owes on <paramref name="claim"/>: principal plus fees, less PF Mutual's share and payments; 0 unless open.</summary>
    internal static long Owed(NativeClaim claim,bool ignoreStatus=false)=>
        !ignoreStatus&&claim.Status!=Open?0:Math.Max(0,claim.Principal+claim.Fees-claim.InsurerShare-claim.Paid);

    private static void Remember(NativeJusticeLedger ledger,string uid)
    {
        ledger.RecentCivil.Add(uid);
        if(ledger.RecentCivil.Count>NativeJusticePolicy.MaximumRecentCivil)ledger.RecentCivil.RemoveRange(0,ledger.RecentCivil.Count-NativeJusticePolicy.MaximumRecentCivil);
    }

    private static bool SameIncident(NativeIncidentMark mark,NativeIncident incident)=>mark.VictimId==incident.VictimId&&mark.System==incident.System
        &&mark.ServerClock==incident.ServerClock&&mark.FirstTime==incident.FirstTime&&mark.StartedPlayed==incident.StartedPlayed;
    private static void Mark(NativeJusticeLedger ledger,NativeIncident incident)
    {
        var mark=ledger.History.FirstOrDefault(value=>SameIncident(value,incident));
        if(mark is null)
        {
            ledger.History.Add(mark=new(){VictimId=incident.VictimId,System=incident.System,StartedPlayed=incident.StartedPlayed,FirstTime=incident.FirstTime,ServerClock=incident.ServerClock});
            if(ledger.History.Count>NativeJusticePolicy.MaximumHistory)ledger.History.RemoveRange(0,ledger.History.Count-NativeJusticePolicy.MaximumHistory);
        }
        mark.Class=incident.Class;mark.Events=incident.Events;mark.Context=incident.Context;
    }

    // ---------------- government (design 4.1) ----------------

    /// <summary>
    /// The claimant's government code, fixed on the claim when it opens: a minor faction of the current system's document with a known government;
    /// null when unknown (a power, a faction outside the document, a government the rules do not name), and Corporate rules then apply (design 4.1, 4.2).
    /// </summary>
    internal static string? GovernmentOf(INativeFactionDirectory factions,ulong system,ulong claimant)
    {
        var code=factions.Factions(system)?.FirstOrDefault(value=>value.Id==claimant)?.Government;
        code=code is "prison" or "prisoncolony"?"prisoncolony":code;
        return code is not null&&Governments.Contains(code)?code:null;
    }
    private static string GovernmentToken(string? government)=>government??"unknown";

    /// <summary>
    /// The money factor in percent (design 4.1 "g"; 3.2 the x2 for againstAuthority on M and D, applied by the caller only for those). Unknown and
    /// powers: Corporate 1.0. Theocracy charges M and D at 0.5 and an offence at 1.0 (its 2.0 is for attacks, not in the ledger yet).
    /// </summary>
    internal static int FactorPercent(string? government,string type,bool againstAuthority)
    {
        var g=government switch
        {
            "democracy" or "confederacy"=>80,"dictatorship"=>150,"feudal" or "patronage"=>120,"theocracy"=>type is Misfire or Doubtful?50:100,
            "cooperative"=>70,"communism"=>130,_=>100,
        };
        return againstAuthority?g*NativeJusticePolicy.AgainstAuthorityFactor:g;
    }
    /// <summary>Applies a factor in percent, rounding half away from zero (claims of 0 FactorPercent, from slice 1, are 100 %).</summary>
    internal static long Scale(long amount,int percent)=>percent is 0 or 100?amount:(long)Math.Round(amount*(decimal)percent/100m,MidpointRounding.AwayFromZero);

    // ---------------- deadlines (design 3.4) ----------------

    /// <summary>
    /// The deadline rules at <paramref name="played"/>, in place: an open M or D claim is written off at its due mark; an open O claim takes one late
    /// fee (+10 % of what it still owes) at its due mark and is written off at its statute (40 h played after opening). A claim with a queued payment
    /// is skipped (the commander acted; the payment settles it at the main menu, or the queue is dropped and the next sweep applies). Also prunes
    /// the insured events and incident marks past their windows. Returns how many claims changed.
    /// </summary>
    internal static int Sweep(NativeJusticeLedger ledger,long played,long now)
    {
        var changed=0;
        foreach(var claim in ledger.Claims.Where(value=>value.Status==Open&&!Queued(ledger,value.Id)))
        {
            if(claim.Class==Offence)
            {
                // Slice 4: an active summons keeps its claims alive (design 3.4 "unless a summons is active"); without summons nothing changes.
                if(played>=checked(claim.OpenedPlayed+NativeJusticePolicy.OffenceStatutePlayed)){if(!NativeJusticeSummons.Holds(ledger,claim.Id)){Close(claim,WrittenOff,now);changed++;}}
                else if(played>=claim.DuePlayed&&!claim.LateFee)
                {
                    // UpdatedUtc is left alone: it is the last event's time, the window in which a new fine of the same crime joins the claim.
                    claim.LateFee=true;claim.Fees=checked(claim.Fees+Scale(Owed(claim),NativeJusticePolicy.OffenceLateFeePercent));changed++;
                }
            }
            else if(played>=claim.DuePlayed){Close(claim,WrittenOff,now);changed++;}
        }
        ledger.InsuredEvents.RemoveAll(value=>value>played||played-value>=NativeJusticePolicy.InsuranceWindowPlayed);
        ledger.History.RemoveAll(value=>value.StartedPlayed>played||played-value.StartedPlayed>NativeJusticePolicy.HistoryWindowPlayed);
        ledger.Waivers.RemoveAll(value=>value.Played>played||played-value.Played>=NativeJusticeActions.TheocracyWindowPlayed);
        return changed;
    }
    /// <summary><see cref="Sweep"/> on the stored ledger (chat commands and the main-menu settlement run inside their transaction), logged when it changed something.</summary>
    internal static void Sweep(AccountState account,long now)
    {
        var ledger=account.NativeJustice??=new();
        var changed=Sweep(ledger,NativeNotoriety.Played(account),now);
        if(changed>0)DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","business.combat","justice.sweep","Claim deadlines applied.",
            new Dictionary<string,string?>{["changed"]=changed.ToString(CultureInfo.InvariantCulture)});
    }
    internal static void Close(NativeClaim claim,string status,long now){claim.Status=status;claim.ClosedUtc=now;claim.UpdatedUtc=now;}

    /// <summary>Marks combat (a credited kill, or a crime the client recorded without a jurisdiction: a wanted target) at the event's clock.</summary>
    internal static void NoteCombat(AccountState account,long fTime,long now)
    {
        var ledger=account.NativeJustice??=new();var (time,server)=EventTime(fTime,now);
        ledger.LastCombatTime=time;ledger.LastCombatServerClock=server;
    }

    /// <summary>One <c>business.combat</c> <c>justice.incident</c> line per new civil-ledger event against a jurisdiction (never on a retry). No ids or names.
    /// Unknown crime types also log <c>justice.unknown-crime</c> with the type only (design 5.2).</summary>
    internal static void Log(Assessment verdict,string reply,string? unknownType=null)
    {
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","business.combat","justice.incident",
            "Crime classified by the frontier justice rule.",new Dictionary<string,string?>
            {
                ["crimeType"]=verdict.CrimeType,["events"]=verdict.Events.ToString(CultureInfo.InvariantCulture),["span"]=verdict.Span.ToString(CultureInfo.InvariantCulture),
                ["context"]=verdict.Context?"1":"0",["contextSource"]=verdict.ContextSource,["class"]=verdict.Class,["government"]=verdict.Government,
                ["clock"]=verdict.Server?"server":"fTime",["claim"]=verdict.Claim,["reply"]=reply,
            });
        if(unknownType is not null)DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","business.combat","justice.unknown-crime",
            "A crime type with no mapping was recorded as a misfire claim.",new Dictionary<string,string?>{["crimeType"]=unknownType.Length<=64?unknownType:unknownType[..64]});
    }

    /// <summary>The claimant's display name, stored with the claim: the current system's document, else a fixed label (powers are not in it).</summary>
    private static string ClaimantName(INativeFactionDirectory factions,ulong system,ulong id)
    {
        var name=factions.Factions(system)?.FirstOrDefault(value=>value.Id==id)?.Name;
        if(string.IsNullOrWhiteSpace(name)||name.Any(char.IsControl))
            name=id<=uint.MaxValue&&NativePowerplayAssignments.PowerIds.Contains((uint)id)?"Powerplay power "+id.ToString(CultureInfo.InvariantCulture)
                :"Faction "+id.ToString(CultureInfo.InvariantCulture);
        return ClipName(name);
    }
    internal static string ClipName(string name)
    {
        name=new string(name.Where(c=>!char.IsControl(c)).ToArray());
        return name.Length<=NativeJusticePolicy.MaximumNameChars?name:name[..(char.IsHighSurrogate(name[NativeJusticePolicy.MaximumNameChars-1])?NativeJusticePolicy.MaximumNameChars-1:NativeJusticePolicy.MaximumNameChars)];
    }

    // ---------------- /account ----------------

    /// <summary>
    /// The /account reply (CHAT-COMMANDS.md): the open claims (what is owed after PF Mutual, fees and payments), oldest first, at most
    /// <see cref="NativeJusticePolicy.MaximumAccountRows"/> rows, each with its id for /pay and /dispute; then the PF Mutual usage and the queued
    /// payments. The caller ran <see cref="Sweep(AccountState,long)"/> first.
    /// </summary>
    internal static string AccountText(AccountState account)
    {
        var ledger=account.NativeJustice??new();var played=NativeNotoriety.Played(account);
        var open=ledger.Claims.Where(value=>value.Status==Open).ToArray();
        var insurance="PF Mutual: "+InsuredUsed(ledger,played)+"/"+NativeJusticePolicy.InsuredEventsPer24h+" insured misfire events used in the last 24 h of play.";
        // Slice 4: the active and refused summonses first (none exist while online.justice.summons is off).
        var cases=NativeJusticeSummons.AccountLines(account);
        if(cases.Length>0)insurance=cases+"\n"+insurance;
        if(open.Length==0)return "You have no open claims.\nMisfires are civil claims here: they never make you Wanted.\n"+insurance;
        var text=new StringBuilder("Open claims (civil; a misfire never makes you Wanted):");
        foreach(var claim in open.Take(NativeJusticePolicy.MaximumAccountRows))
        {
            var left=claim.DuePlayed-played;
            var due=claim.Class==Offence
                ?claim.LateFee?"overdue (late fee added), written off in "+Hours(claim.OpenedPlayed+NativeJusticePolicy.OffenceStatutePlayed-played)
                    :"due in "+Hours(left)+" (then +"+NativeJusticePolicy.OffenceLateFeePercent+"% late fee)"
                :"due in "+Hours(left)+" (written off then)";
            text.Append("\n#").Append(claim.Id.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(claim.ClaimantName).Append(" - ").Append(Credits(Owed(claim)))
                .Append(" - ").Append(ClassName(claim)).Append(", ").Append(claim.Events).Append(claim.Events==1?" event":" events")
                .Append(claim.Context?", in combat":"").Append(claim.InsurerShare>0?", PF Mutual paid "+Credits(claim.InsurerShare):"")
                .Append(claim.Disputed?", disputed":"").Append(" - ").Append(Queued(ledger,claim.Id)?"payment queued":due);
        }
        if(open.Length>NativeJusticePolicy.MaximumAccountRows)text.Append("\n... and ").Append(open.Length-NativeJusticePolicy.MaximumAccountRows).Append(" more.");
        var total=open.Aggregate(0L,(sum,value)=>Math.Min(NativeStationModel.MaximumCredits,sum+Owed(value)));
        text.Append("\nTotal: ").Append(Credits(total)).Append(" in ").Append(open.Length).Append(open.Length==1?" claim.":" claims.");
        text.Append('\n').Append(insurance);
        text.Append("\nPay: /pay <id> or /pay all (no fee docked, +5% in space; paid at your next Save and Exit). Dispute: /dispute <id>.");
        return text.ToString();
        static string Hours(long seconds){seconds=Math.Max(0,seconds);return (seconds/3600>0?seconds/3600+" h ":"")+seconds%3600/60+" min of play";}
    }
    internal static string ClassName(NativeClaim claim)=>claim.Class switch{Doubtful=>"doubtful",Offence when claim.CrimeType==NativeShadowBroker.ExposureCrimeType=>"exposed identity",Offence=>"offence: "+claim.CrimeType,_=>claim.CrimeType is "assault" or "converted"?"misfire":"misfire: "+claim.CrimeType};
    internal static string Credits(long value)=>value.ToString("#,0",CultureInfo.InvariantCulture)+" CR";

    // ---------------- copies and validation ----------------

    /// <summary>A deep copy of the whole ledger: every write builds on one, so a refused request leaves the stored ledger untouched.</summary>
    internal static NativeJusticeLedger Clone(NativeJusticeLedger value)=>UnknownMembers.Carry(value,new NativeJusticeLedger
    {
        Version=value.Version,Sequence=value.Sequence,Claims=value.Claims.Select(Copy).ToList(),Incidents=value.Incidents.Select(Copy).ToList(),
        LastCombatTime=value.LastCombatTime,LastCombatServerClock=value.LastCombatServerClock,RecentCivil=value.RecentCivil.ToList(),LastWaivePlayed=value.LastWaivePlayed,
        History=value.History.Select(mark=>UnknownMembers.Carry(mark,new NativeIncidentMark{VictimId=mark.VictimId,System=mark.System,StartedPlayed=mark.StartedPlayed,FirstTime=mark.FirstTime,
            ServerClock=mark.ServerClock,Context=mark.Context,Events=mark.Events,Class=mark.Class})).ToList(),
        InsuredEvents=value.InsuredEvents.ToList(),PendingPayments=value.PendingPayments.Select(Copy).ToList(),Payments=value.Payments.Select(Copy).ToList(),
        PendingFines=value.PendingFines.Select(fine=>UnknownMembers.Carry(fine,new NativeFinePayment{FactionId=fine.FactionId,Value=fine.Value,Fee=fine.Fee,QueuedUtc=fine.QueuedUtc,Source=fine.Source,Crime2Scope=fine.Crime2Scope,QuotedFine=fine.QuotedFine,Reservation=fine.Reservation})).ToList(),
        ConvertedUtc=value.ConvertedUtc,Waivers=value.Waivers.Select(waiver=>UnknownMembers.Carry(waiver,new NativeJusticeWaiver{ClaimantId=waiver.ClaimantId,Played=waiver.Played})).ToList(),
        SummonsSequence=value.SummonsSequence,Summonses=value.Summonses.Select(NativeJusticeSummons.Copy).ToList(),
    });
    internal static NativeClaim Copy(NativeClaim value)=>UnknownMembers.Carry(value,new NativeClaim{Id=value.Id,Class=value.Class,ClaimantId=value.ClaimantId,ClaimantName=value.ClaimantName,
        JurisdictionId=value.JurisdictionId,System=value.System,CrimeType=value.CrimeType,Events=value.Events,Context=value.Context,AgainstAuthority=value.AgainstAuthority,
        OpenedPlayed=value.OpenedPlayed,OpenedUtc=value.OpenedUtc,UpdatedUtc=value.UpdatedUtc,DuePlayed=value.DuePlayed,Principal=value.Principal,Status=value.Status,
        Paid=value.Paid,Settlement=value.Settlement,Disputed=value.Disputed,DisputedFrom=value.DisputedFrom,ClosedUtc=value.ClosedUtc,Government=value.Government,
        Fees=value.Fees,InsurerShare=value.InsurerShare,FactorPercent=value.FactorPercent,LateFee=value.LateFee,Bailed=value.Bailed});
    private static NativeIncident Copy(NativeIncident value)=>UnknownMembers.Carry(value,new NativeIncident{VictimId=value.VictimId,System=value.System,FirstTime=value.FirstTime,LastTime=value.LastTime,
        ServerClock=value.ServerClock,Events=value.Events,Context=value.Context,Class=value.Class,ClaimId=value.ClaimId,StartedPlayed=value.StartedPlayed});
    private static NativeJusticePayment Copy(NativeJusticePayment value)=>UnknownMembers.Carry(value,new NativeJusticePayment{ClaimId=value.ClaimId,Amount=value.Amount,Fee=value.Fee,Remote=value.Remote,
        QueuedUtc=value.QueuedUtc,SettledUtc=value.SettledUtc,Source=value.Source,Mode=value.Mode,PerClaim=value.PerClaim});

    /// <summary>Load-time validation (StateStore), as for the other server-side ledgers. Null is an absent ledger (an empty one is used).</summary>
    internal static bool Valid(NativeJusticeLedger? ledger)
    {
        if(ledger is null)return true;
        if(ledger.Version!=NativeJusticeLedger.CurrentVersion||ledger.Claims is not {} claims||ledger.Incidents is not {} incidents||ledger.RecentCivil is not {} civil
            ||ledger.Summonses is null||ledger.History is not {} history||ledger.InsuredEvents is not {} insured||ledger.PendingPayments is not {} pending||ledger.Payments is not {} payments
            ||ledger.Waivers is not {} waivers||waivers.Count>NativeJusticePolicy.MaximumWaivers||waivers.Any(value=>value is null)
            ||ledger.PendingFines is not {} fines||fines.Count>2*NativeCrime2Ledger.MaximumJurisdictions
            ||!NativeJusticeSummons.Valid(ledger))return false;
        if(claims.Count>NativeJusticePolicy.MaximumClaims||incidents.Count>NativeJusticePolicy.MaximumIncidents||civil.Count>NativeJusticePolicy.MaximumRecentCivil
            ||history.Count>NativeJusticePolicy.MaximumHistory||insured.Count>NativeJusticePolicy.MaximumInsured||pending.Count>NativeJusticePolicy.MaximumClaims
            ||payments.Count>NativeJusticePolicy.MaximumPayments)return false;
        static bool Credit(long value)=>value is >=0 and <=NativeStationModel.MaximumCredits;
        if(claims.Any(value=>value is null||value.Id==0||value.Id>ledger.Sequence||value.Class is not(Misfire or Doubtful or Offence)||value.Events is <1 or >NativeCombatServices.MaximumQuantity
            ||!Credit(value.Principal)||value.ClaimantName is null||value.ClaimantName.Length>NativeJusticePolicy.MaximumNameChars
            ||value.CrimeType is null||value.CrimeType.Length is 0 or >64||value.Status is null||!Statuses.Contains(value.Status)
            ||!Credit(value.Paid)||!Credit(value.Fees)||!Credit(value.InsurerShare)||value.Settlement is not(null or NativeJusticeActions.Damages or NativeJusticeActions.Lawyer)
            ||value.DisputedFrom is <0||value.Government is {Length:>NativeJusticePolicy.MaximumGovernmentChars}||value.FactorPercent is <0 or >NativeJusticePolicy.MaximumFactorPercent))return false;
        if(claims.Select(value=>value.Id).Distinct().Count()!=claims.Count)return false;
        if(incidents.Any(value=>value is null||value.Events is <1 or >int.MaxValue-1||value.LastTime<value.FirstTime||value.Class is not(Misfire or Doubtful or Attack)
            ||value.ClaimId>ledger.Sequence))return false;
        if(incidents.Select(value=>(value.VictimId,value.System)).Distinct().Count()!=incidents.Count)return false;
        if(history.Any(value=>value is null||value.Events<1||value.Class is not(Misfire or Doubtful or Attack)))return false;
        if(pending.Any(value=>value is null||value.ClaimId==0||value.ClaimId>ledger.Sequence||!Credit(value.Amount)||!Credit(value.Fee)||value.Source is not {Length:>0 and <=16}
            ||!NativeJusticeActions.ValidMode(value.Mode))
            ||pending.Select(value=>value.ClaimId).Distinct().Count()!=pending.Count)return false;
        if(fines.Any(value=>value is null||value.Value<=0||!Credit(value.Value)||!Credit(value.Fee)||value.Source is not {Length:>0 and <=16}
            ||value.Reservation==Guid.Empty
            ||(value.Crime2Scope is null?value.FactionId==0||value.QuotedFine!=null||value.Reservation!=null:
                value.Crime2Scope is not ("faction" or "power")||value.QuotedFine is not >=0||value.QuotedFine>value.Value))
            ||fines.Count(value=>value.Crime2Scope is null)>NativeCombatServices.MaximumBounties
            ||fines.Select(value=>(value.Crime2Scope,value.FactionId)).Distinct().Count()!=fines.Count)return false;
        if(payments.Any(value=>value is null||value.ClaimId==0||value.ClaimId>ledger.Sequence||!Credit(value.Amount)||!Credit(value.Fee)||value.Source is not {Length:>0 and <=16}
            ||!NativeJusticeActions.ValidMode(value.Mode)))return false;
        return civil.All(value=>value is {Length:>0 and <=32});
    }
}

/// <summary>
/// Per-account justice ledger (AccountState.NativeJustice; FRONTIER-JUSTICE-DESIGN.md section 9.1, the slice 1 and 2 subset). Server-side, beside the
/// combat ledger, committed in the same StateStore transaction; an admin save import keeps it (it resets only the combat ledger). Absent in
/// older state files, which load an empty ledger. Slice 2 members are additive (older ledgers load them empty; the version stays 1).
/// </summary>
public sealed class NativeJusticeLedger
{
    internal const int CurrentVersion=1;
    public int Version{get;set;}=CurrentVersion;
    /// <summary>The last claim id allocated (ids increase monotonically).</summary>
    public ulong Sequence{get;set;}
    public List<NativeClaim> Claims{get;set;}=[];
    /// <summary>The latest incident per (victim faction or power, system), at most 64.</summary>
    public List<NativeIncident> Incidents{get;set;}=[];
    /// <summary>The latest credited kill or crime without recordFactionId (combat context), on the clock <see cref="LastCombatServerClock"/> names.</summary>
    public long? LastCombatTime{get;set;}
    /// <summary>True when <see cref="LastCombatTime"/> is server UTC (the event carried no fTime), false when it is the client's fTime.</summary>
    public bool LastCombatServerClock{get;set;}
    /// <summary>crime/commit uids answered civil (misfire, doubtful, a fine or unknown type moved to the ledger), bounded like RecentCrimes, so a
    /// retried uid gets its original reply.</summary>
    public List<string> RecentCivil{get;set;}=[];
    /// <summary>Played seconds of the last Theocracy dispute waiver (any claimant); null in older state. Kept for the terminal branch's shape; the
    /// rule reads <see cref="Waivers"/> (one waiver per claimant per 24 h played).</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public long? LastWaivePlayed{get;set;}
    /// <summary>Slice 2: the latest Theocracy waiver per claimant (design 3.6, lead decision 2026-11-07: one per claimant faction per 24 h played),
    /// at most 64; entries older than the window are pruned by the sweep.</summary>
    public List<NativeJusticeWaiver> Waivers{get;set;}=[];
    /// <summary>Slice 2: D and A incident marks of the last 7 days played (harassment; T4 later), at most 128.</summary>
    public List<NativeIncidentMark> History{get;set;}=[];
    /// <summary>Slice 2: played seconds of the misfire events PF Mutual paid (the 20 per 24 h limit), at most 64.</summary>
    public List<long> InsuredEvents{get;set;}=[];
    /// <summary>Slice 2: claim payments queued by /pay, applied at the next main-menu call (never in flight: NativeJusticeActions.Queue).</summary>
    public List<NativeJusticePayment> PendingPayments{get;set;}=[];
    /// <summary>Game fines and bounties queued from the terminal (Interstellar Factors rules), paid at the next main-menu call
    /// (<see cref="NativeFinePayments"/>), at most one per faction and <see cref="NativeCombatServices.MaximumBounties"/>; empty in older state.</summary>
    public List<NativeFinePayment> PendingFines{get;set;}=[];
    /// <summary>Slice 2: the settled payments, newest last, at most 128 (the ledger's own wallet rows; the terminal wallet records them too).</summary>
    public List<NativeJusticePayment> Payments{get;set;}=[];
    /// <summary>Server UTC when /justice convert ran (it runs once); null before.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public long? ConvertedUtc{get;set;}
    /// <summary>Slice 4: the last summons id allocated (0 in older state).</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public ulong SummonsSequence{get;set;}
    /// <summary>Slice 4: the summonses (active, refused, and the latest closed ones), at most 32; empty in older state and while the switch is off.</summary>
    public List<NativeSummons> Summonses{get;set;}=[];
}
/// <summary>One civil claim: the misfire or doubtful assaults of one incident (slice 1), or a fine, stray shot or unknown crime (slice 2).</summary>
public sealed class NativeClaim
{
    public ulong Id{get;set;}
    /// <summary>M (misfire), D (doubtful; once any event of the incident was doubtful) or O (offence: a fine).</summary>
    public string Class{get;set;}=NativeJustice.Misfire;
    /// <summary>The victim faction or power (M, D), or the jurisdiction (O, and M without a victim).</summary>
    public ulong ClaimantId{get;set;}
    public string ClaimantName{get;set;}="";
    /// <summary>The jurisdiction the client recorded the crime against (recordFactionId).</summary>
    public ulong JurisdictionId{get;set;}
    public ulong System{get;set;}
    /// <summary>The crime type: assault, a fine type, fireInNoFireZone, an unknown type, or "converted" (/justice convert).</summary>
    public string CrimeType{get;set;}="assault";
    /// <summary>Events counted (M and D: each 100 cr, or 50 for a no-fire-zone shot, the principal capped at 500 before the factor; O: each its fine).</summary>
    public long Events{get;set;}
    public bool Context{get;set;}
    /// <summary>The client's againstAuthority flag (x2 on M and D claims opened in slice 2: <see cref="FactorPercent"/>).</summary>
    public bool AgainstAuthority{get;set;}
    /// <summary>Played seconds (Exploration/Time_Played) at opening, and the played mark the claim is due at.</summary>
    public long OpenedPlayed{get;set;}
    public long DuePlayed{get;set;}
    /// <summary>Server UTC (unix seconds) at opening and at the last change.</summary>
    public long OpenedUtc{get;set;}
    public long UpdatedUtc{get;set;}
    /// <summary>The claim amount after the government factor (before fees, PF Mutual's share and payments).</summary>
    public long Principal{get;set;}
    public string Status{get;set;}=NativeJustice.Open;
    /// <summary>Credits paid toward the claim; 0 in older state.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public long Paid{get;set;}
    /// <summary>How a paid claim was settled: "damages" (or "lawyer", terminal); null otherwise and in older state.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? Settlement{get;set;}
    /// <summary>The one dispute was used (design 3.6); <see cref="DisputedFrom"/> is the principal before it.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool Disputed{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public long? DisputedFrom{get;set;}
    /// <summary>Server UTC when the claim was paid, covered, waived or written off; null while open and in older state.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public long? ClosedUtc{get;set;}
    /// <summary>The claimant's government code for the money and appeal rules (design 4.1), fixed at opening; null = unknown (Corporate applies).</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? Government{get;set;}
    /// <summary>Late fees (an overdue offence: +10 % once); 0 in older state.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public long Fees{get;set;}
    /// <summary>What PF Mutual paid of the principal (design 3.3); 0 in older state.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public long InsurerShare{get;set;}
    /// <summary>The money factor in percent (government g, x2 for againstAuthority on M and D), fixed at opening; 0 in older state = 100 %.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public int FactorPercent{get;set;}
    /// <summary>The offence late fee was applied (once).</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool LateFee{get;set;}
    /// <summary>Slice 4: bail was paid on this claim (once per claim); false in older state.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool Bailed{get;set;}
}
/// <summary>One incident: the assault events of one key joined while each is within the gap of the previous one.</summary>
public sealed class NativeIncident
{
    public ulong VictimId{get;set;}
    public ulong System{get;set;}
    /// <summary>First and last event time on the incident's clock (fTime, or server UTC when <see cref="ServerClock"/>).</summary>
    public long FirstTime{get;set;}
    public long LastTime{get;set;}
    public bool ServerClock{get;set;}
    public int Events{get;set;}
    /// <summary>Any event of the incident had combat context.</summary>
    public bool Context{get;set;}
    /// <summary>The worst class so far (M, D or A); A is sticky.</summary>
    public string Class{get;set;}=NativeJustice.Misfire;
    /// <summary>The incident's civil claim, 0 when none (an attack-only incident, an anarchy claimant, or a claim dropped at the bound).</summary>
    public ulong ClaimId{get;set;}
    public long StartedPlayed{get;set;}
}
/// <summary>A D or A incident kept for counting (design 9.1 History): harassment now, the T4 Hostile rule later.</summary>
public sealed class NativeIncidentMark
{
    public ulong VictimId{get;set;}
    public ulong System{get;set;}
    public long StartedPlayed{get;set;}
    /// <summary>The incident's first event time on its own clock (the harassment gap is measured on it when two marks share the clock).</summary>
    public long FirstTime{get;set;}
    public bool ServerClock{get;set;}
    public bool Context{get;set;}
    public int Events{get;set;}
    public string Class{get;set;}=NativeJustice.Doubtful;
}
/// <summary>The latest Theocracy dispute waiver granted by one claimant (played seconds).</summary>
public sealed class NativeJusticeWaiver
{
    public ulong ClaimantId{get;set;}
    public long Played{get;set;}
}
/// <summary>A claim payment: queued by /pay (<see cref="SettledUtc"/> null), or settled at the main menu (the ledger's wallet row).</summary>
public sealed class NativeJusticePayment
{
    public ulong ClaimId{get;set;}
    /// <summary>Owed when queued; the credits charged for the claim when settled.</summary>
    public long Amount{get;set;}
    /// <summary>The 5 % transfer fee (queued in space); 0 when queued docked.</summary>
    public long Fee{get;set;}
    /// <summary>Queued while not docked: the fee applies.</summary>
    public bool Remote{get;set;}
    public long QueuedUtc{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public long? SettledUtc{get;set;}
    /// <summary>Where it came from: "chat" (later "terminal").</summary>
    public string Source{get;set;}="chat";
    /// <summary>Slice 4: how a summons is paid (<c>bail</c>, <c>lawyer</c>, or <c>refusal</c> for a refused summons); null for plain damages (and in
    /// older state). Entries of one summons settle together, all or nothing.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? Mode{get;set;}
    /// <summary>rs93: a lawyer payment of one claim (Mode lawyer; the terminal's dialog, /pay &lt;id&gt; lawyer), not of a summons. Omitted when false. An
    /// older server reads the entry as a summons payment with no summons and drops it unpaid.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool PerClaim{get;set;}
}
