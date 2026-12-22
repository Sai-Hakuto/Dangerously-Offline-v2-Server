using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>What the commander's ship shows against the baseline stored at purchase (docs/SHADOW-BROKER-SPEC.md 5.2).</summary>
public enum NativeShadowCover{None,NameOnly,NameAndCamo}

/// <summary>
/// The temporary ship identity (docs/SHADOW-BROKER-SPEC.md section 5), behind <see cref="SettingVariable"/> (off by default). Everything is server-side and in flight, fed only by routes
/// the client already calls (<c>crime/commit</c>, <c>npc/kill</c>, <c>commander/death</c>); nothing reads the journal. Every value below is POLICY of the spec's sections 5.4 to 5.6.
/// <para>The identity's debts live on its own record (<see cref="NativeShadowIdentity.Debts"/>), not in <see cref="NativeCombatLedger.Bounties"/>: the existing readers of that list assume one
/// row per faction, so they keep meaning "the real pilot" unchanged, and only the points that must see the identity add it (<see cref="Held"/>).</para>
/// </summary>
internal static partial class NativeShadowBroker
{
    internal const string SettingVariable="EDO_SHADOW_IDENTITY";
    internal const long IdentityPrice=5_000_000,LifetimePlayed=30*3600,CooldownPlayed=20*3600,QuietPlayed=30*60;
    internal const double BurnLimit=80,ExposureLevel=100,CamouflageRatio=2.5,WarnLow=50,WarnHigh=80;
    internal const long ExposureClaimPercent=25;
    internal const int MaximumEvents=8;
    private const double DecayCovered=3,DecayNameOnly=1,DecayOff=1;
    internal const string Exposure="exposure",Burnt="burn",Expired="expiry";

    private static readonly Lazy<bool> fromEnvironment=new(()=>Environment.GetEnvironmentVariable(SettingVariable)?.Trim()=="1");
    private static readonly AsyncLocal<bool?> scoped=new();
    /// <summary>The feature is on. Off: the board offers no identity, crimes attach to the real pilot and stored rows stay dormant, nothing deleted.</summary>
    internal static bool Enabled=>scoped.Value??fromEnvironment.Value;
    /// <summary>TEST SEAM: the setting of this execution flow until the scope is disposed.</summary>
    internal static IDisposable Scoped(bool enabled){var before=scoped.Value;scoped.Value=enabled;return new Scope(before);}
    private sealed class Scope(bool? before):IDisposable{public void Dispose()=>scoped.Value=before;}

    internal static NativeShadowIdentity? Active(AccountState account)=>Enabled?account.NativeShadowBroker?.Identity:null;
    /// <summary>Why an identity cannot be bought now, or null (one at a time; the cooldown after any ending).</summary>
    internal static string? Unavailable(NativeShadowBrokerLedger? ledger,long played)=>!Enabled?"identity-off":ledger?.Identity is not null?"identity-held":ledger is {} l&&played<l.CooldownUntilPlayed?"identity-cooldown":null;

    /// <summary>The paint fitted on the ship ("" when none or no slot).</summary>
    internal static string Paint(NativeShipSnapshot ship)=>ship.Modules.FirstOrDefault(slot=>slot.Name=="PaintJob")?.Module?.Name??"";
    /// <summary>The cover right now, computed from the current save (nothing cached, so it cannot go stale).</summary>
    internal static NativeShadowCover CoverOf(NativeCommanderSave save,NativeShadowIdentity identity)
    {
        var (name,ident,paint)=Differs(save,identity);
        if(save.Snapshot.CurrentVesselId!=identity.VesselId||(!name&&!ident))return NativeShadowCover.None;
        return paint?NativeShadowCover.NameAndCamo:NativeShadowCover.NameOnly;
    }
    /// <summary>What differs from the baseline on the bound ship (a removed paint is not camouflage: only a different fitted one is).</summary>
    internal static (bool Name,bool Ident,bool Paint) Differs(NativeCommanderSave save,NativeShadowIdentity identity)
    {
        var label=save.ShipLabels.GetValueOrDefault(identity.VesselId);var ship=save.Snapshot.Vessels.FirstOrDefault(value=>value.Id==identity.VesselId);
        var paint=ship is null?"":Paint(ship);
        return ((label?.Name??"")!=identity.BaselineName,(label?.Ident??"")!=identity.BaselineIdent,paint.Length>0&&paint!=identity.BaselinePaint);
    }

    // ---------------------------------------------------------------- the meter (pure)
    /// <summary>The meter now, a pure function of the stored mark, the played time and the cover: reads never write, it is stored only at events.</summary>
    internal static double Meter(NativeShadowIdentity identity,NativeShadowCover cover,long played)
    {
        if(played<=identity.MarkPlayed)return identity.Suspicion;
        // The cover can have changed since the mark and only events store it, so the fast rate needs camouflage at both ends: fitting a paint just before a read gains nothing.
        var fast=cover==NativeShadowCover.NameAndCamo&&identity.MarkCover==NativeShadowCover.NameAndCamo;
        var (rate,start)=cover==NativeShadowCover.None?(DecayOff,identity.MarkPlayed):(fast?DecayCovered:DecayNameOnly,Math.Max(identity.MarkPlayed,identity.LastEventPlayed+QuietPlayed));
        return Math.Max(0,identity.Suspicion-rate*Math.Max(0,played-start)/3600d);
    }
    internal static string Band(double meter)=>meter>=WarnHigh?"edge":meter>=WarnLow?"watched":"calm";
    internal static string BandLabel(double meter)=>meter>=WarnHigh?Tr("На грани","On the edge"):meter>=WarnLow?Tr("Под наблюдением","Watched"):Tr("Спокойно","Calm");
    internal static double Weighted(double nameOnly,NativeShadowCover cover)=>cover==NativeShadowCover.NameAndCamo?nameOnly/CamouflageRatio:nameOnly;
    /// <summary>Spec table 5.4, the "name only" column, for one crime with a resolved jurisdiction (a crime without one is fire at a wanted target: not a crime).</summary>
    internal static double CrimePoints(string crime,string? assaultClass)
    {
        // M and D are the assault verdicts of FRONTIER-JUSTICE-DESIGN.md 5.1; the justice ledger also labels an unknown type "M", which the table lists as "any other crime".
        if(crime=="assault")return assaultClass switch{NativeJustice.Misfire=>0,NativeJustice.Doubtful=>2.5,_=>6};
        if(NativeCombatServices.CrimeIsFine(crime))return 1.5;
        return crime switch{"onFoot_murder"=>8,"murder"=>15,_=>2.5};
    }
    internal static double KillPoints(string vessel,bool warzone,bool thargoid)=>thargoid?0.25:vessel=="humanoid"||warzone?0.5:vessel=="ship"?1:0;

    // ---------------------------------------------------------------- feeding (inside the route's own transaction)
    /// <summary>The identity that takes this crime's debt: active, and its cover is on.</summary>
    internal static NativeShadowIdentity? Covering(AccountState account,NativeCommanderSave save)=>Active(account) is {} identity&&CoverOf(save,identity)!=NativeShadowCover.None?identity:null;
    internal static int IdentityRows(AccountState account)=>account.NativeShadowBroker?.Identity?.Debts.Count??0;
    /// <summary>A debt row on the identity (one per faction; identity rows share the commander's row bound).</summary>
    internal static void Debt(AccountState account,NativeShadowIdentity identity,ulong faction,string name,ulong superpower,long value,bool murder,bool fine,bool shipCrime,ulong system=0)
    {
        var row=identity.Debts.FirstOrDefault(entry=>entry.FactionId==faction);
        if(row is null)
        {
            if(identity.Debts.Count+account.NativeCombat.Bounties.Count>=NativeCombatServices.MaximumBounties)throw new NativeDataException(409,"The native bounty ledger is full.");
            identity.Debts.Add(row=new(){FactionId=faction,FactionName=name,Superpower=superpower});
        }
        row.Value=Math.Min(NativeStationModel.MaximumCredits,checked(row.Value+value));row.Murder|=murder;
        if(fine)row.Fines=Math.Min(row.Value,checked(row.Fines+value));
        row.ShipCrime|=shipCrime;
        if(system!=0)row.SystemAddress=system;
    }
    /// <summary>Called once per new kill (after the route's uid check).</summary>
    internal static void Kill(AccountState account,NativeCommanderSave save,string vessel,bool warzone,bool thargoid,long now)=>
        Feed(account,save,thargoid?"kill.thargoid":vessel=="humanoid"?"kill.foot":warzone?"kill.bond":"kill",KillPoints(vessel,warzone,thargoid),now);
    /// <summary>Called once per new crime with a resolved jurisdiction (after the route's uid check and after the justice ledger was assigned).</summary>
    internal static void Crime(AccountState account,NativeCommanderSave save,string crime,string? assaultClass,long now)=>
        Feed(account,save,crime.Length<=32?crime:crime[..32],CrimePoints(crime,assaultClass),now);
    private static void Feed(AccountState account,NativeCommanderSave save,string kind,double nameOnly,long now)
    {
        if(Active(account) is not {} identity)return;
        try
        {
            var played=NativeNotoriety.Played(account);
            if(Sweep(account,now))return;
            var cover=CoverOf(save,identity);
            var before=Meter(identity,cover,played);
            identity.Suspicion=before;identity.MarkPlayed=Math.Max(identity.MarkPlayed,played);identity.MarkCover=cover;
            if(cover==NativeShadowCover.None||nameOnly<=0){Log("shadow.meter",("event",kind),("delta","0"),("meter",Text(before)),("cover",cover.ToString()));return;}
            var delta=Weighted(nameOnly,cover);var meter=Math.Min(ExposureLevel,before+delta);
            var sincePrevious=played-identity.LastEventPlayed;
            identity.Suspicion=meter;identity.LastEventPlayed=played;
            identity.Events.Add(new(){Kind=kind,Delta=delta,Played=played});
            if(identity.Events.Count>MaximumEvents)identity.Events.RemoveRange(0,identity.Events.Count-MaximumEvents);
            // Time_Played freshness (spec 5.4 UNKNOWN): sincePlayed 0 on consecutive events means the counter only moves at save points.
            Log("shadow.meter",("event",kind),("delta",Text(delta)),("meter",Text(meter)),("cover",cover.ToString()),("sincePlayed",sincePrevious.ToString(CultureInfo.InvariantCulture)));
            if(meter>=ExposureLevel){Expose(account,identity,"meter",now);return;}
            if(before<WarnHigh&&meter>=WarnHigh)Mail(account,BrokerMail.EdgeSubject,BrokerMail.EdgeBody,now);
            else if(before<WarnLow&&meter>=WarnLow)Mail(account,BrokerMail.WatchSubject,BrokerMail.WatchBody,now);
        }
        catch(Exception error)when(error is ArgumentException or InvalidOperationException or OverflowException or InvalidDataException or NativeDataException)
        {
            OfflineDiagnostics.Current?.Write("warning","business.combat","shadow.meter.failed","The shadow identity could not be updated; the route goes on.",exception:error);
        }
    }

    // ---------------------------------------------------------------- what answers for the commander
    /// <summary>
    /// The rows that answer for the commander right now: the real pilot's, plus the active identity's while its ship is in use (spec 5.3), one row per faction as the client's
    /// legal state expects. The rows returned are copies when an identity is merged in, so the caller must not write through them.
    /// </summary>
    internal static IReadOnlyList<NativeBounty> Held(AccountState account)
    {
        var real=account.NativeCombat.Bounties;
        if(Active(account) is not {Debts.Count:>0} identity||account.NativeSave is not {} save||save.Snapshot.CurrentVesselId!=identity.VesselId)return real;
        var merged=real.Select(Copy).ToList();
        foreach(var row in identity.Debts)
        {
            if(merged.FirstOrDefault(value=>value.FactionId==row.FactionId) is {} same)Merge(same,row);
            else merged.Add(Copy(row));
        }
        return merged;
    }
    /// <summary>The identity's rows of these factions that are in force (crime/pay): their total, then they are removed. Null factions: all of them (a surrender).</summary>
    internal static long TakeHeld(AccountState account,IReadOnlyCollection<ulong>? factions)
    {
        if(Active(account) is not {} identity||account.NativeSave is not {} save||save.Snapshot.CurrentVesselId!=identity.VesselId)return 0;
        var taken=identity.Debts.Where(row=>factions is null||factions.Contains(row.FactionId)).ToArray();
        identity.Debts=identity.Debts.Except(taken).ToList();
        return taken.Aggregate(0L,(sum,row)=>Math.Min(NativeStationModel.MaximumCredits,sum+row.Value));
    }
    /// <summary>Every identity row, in force or dormant (the crime statistics count the crime whoever owes it).</summary>
    internal static IEnumerable<NativeBounty> AllRows(AccountState account)=>account.NativeShadowBroker?.Identity?.Debts??[];
    private static NativeBounty Copy(NativeBounty row)=>UnknownMembers.Carry(row,new NativeBounty{FactionId=row.FactionId,FactionName=row.FactionName,Superpower=row.Superpower,Value=row.Value,Murder=row.Murder,Fines=row.Fines,ShipCrime=row.ShipCrime,SystemAddress=row.SystemAddress});
    private static void Merge(NativeBounty into,NativeBounty row)
    {
        into.Value=Math.Min(NativeStationModel.MaximumCredits,into.Value+row.Value);into.Fines=Math.Min(into.Value,into.Fines+row.Fines);into.Murder|=row.Murder;into.ShipCrime|=row.ShipCrime;into.SystemAddress??=row.SystemAddress;
        if(into.FactionName.Length==0)into.FactionName=row.FactionName;
        if(into.Superpower==0)into.Superpower=row.Superpower;
    }

    // ---------------------------------------------------------------- endings
    /// <summary>The first death report of a ship death. Destroyed by the system's authority with the cover on: exposure. Never throws: a refused death strands the client.</summary>
    internal static void Died(AccountState account,NativeCommanderSave save,ulong killerFaction,Func<ulong> authority,long now)
    {
        if(Active(account) is not {} identity)return;
        try
        {
            if(Sweep(account,now))return;
            var cover=CoverOf(save,identity);var security=killerFaction!=0&&killerFaction==authority();
            // LIVE-TEST: an NPC of the controlling faction is the proxy for "security" (INFERRED); the killer's name is never logged.
            Log("shadow.question.killer",("securityProxy",security?"true":"false"),("cover",cover.ToString()),("killerFactionKnown",killerFaction!=0?"true":"false"));
            if(security&&cover!=NativeShadowCover.None)Expose(account,identity,"death",now);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","business.combat","shadow.death.failed","The shadow identity was not exposed on death; the death report goes on.",exception:error);
        }
    }
    /// <summary>Applies the endings that need no event: lifetime over, or the bound ship no longer owned (spec 9: as expiry). Returns whether the identity ended.</summary>
    internal static bool Sweep(AccountState account,long now)
    {
        if(Active(account) is not {} identity||account.NativeSave is not {} save)return false;
        var played=NativeNotoriety.Played(account);
        var owned=save.Snapshot.Vessels.Any(value=>value.Id==identity.VesselId);
        if(owned&&played-identity.StartPlayed<LifetimePlayed)return false;
        if(Meter(identity,CoverOf(save,identity),played)<BurnLimit)End(account,identity,Expired,played,now,BrokerMail.ExpiredSubject,BrokerMail.ExpiredBody);
        else Expose(account,identity,owned?"expiry":"sold",now);
        return true;
    }
    /// <summary>Why the identity cannot be burned here, or null (docked at a Black Market station, meter under the limit).</summary>
    internal static string? BurnRefusal(NativeShadowIdentity identity,double meter,bool blackMarket)=>
        !blackMarket?Tr("Сжечь прикрытие можно только в доке станции с чёрным рынком.","A cover can be burned only when docked at a station with a black market.")
            :meter>=BurnLimit?Tr("Прикрытие слишком на виду: шкала 80 и выше.","The cover is too exposed: the meter is 80 or higher."):null;
    internal static void Burn(AccountState account,NativeShadowIdentity identity,long now)=>
        End(account,identity,Burnt,NativeNotoriety.Played(account),now,BrokerMail.BurntSubject,BrokerMail.BurntBody);
    private static void End(AccountState account,NativeShadowIdentity identity,string kind,long played,long now,string subject,string body)
    {
        var ledger=account.NativeShadowBroker!;
        ledger.Identity=null;ledger.CooldownUntilPlayed=played+CooldownPlayed;ledger.LastEnding=kind;
        // A surrender waiting on rows that have just gone would leave the rescue screen with no way out (crime/pay and /justice convert clear it the same way).
        if(account.NativeCombat.Bounties.Count==0)account.NativeCombat.Handin=null;
        Log("shadow.ending",("kind",kind),("debtRows",identity.Debts.Count.ToString(CultureInfo.InvariantCulture)));
        Mail(account,subject,body,now);
    }
    /// <summary>The debts move to the real pilot at face value, merged per faction, and a separate civil claim for 25 % of the moved total is opened (spec 5.5).</summary>
    private static void Expose(AccountState account,NativeShadowIdentity identity,string cause,long now)
    {
        var combat=account.NativeCombat;var rows=combat.Bounties.Select(Copy).ToList();
        var total=0L;
        foreach(var row in identity.Debts)
        {
            total=Math.Min(NativeStationModel.MaximumCredits,total+row.Value);
            if(rows.FirstOrDefault(value=>value.FactionId==row.FactionId) is {} same){Merge(same,row);continue;}
            if(rows.Count<NativeCombatServices.MaximumBounties){rows.Add(Copy(row));continue;}
            // The shared bound makes this unreachable; a full ledger must still not lose the debt or refuse the route.
            Merge(rows.OrderByDescending(value=>value.Value).First(),row);
        }
        combat.Bounties=rows;
        if(identity.Debts.Count>0&&total>0)ClaimExposure(account,identity,total,now);
        Log("shadow.exposure",("cause",cause),("rows",identity.Debts.Count.ToString(CultureInfo.InvariantCulture)),("total",total.ToString(CultureInfo.InvariantCulture)));
        End(account,identity,Exposure,NativeNotoriety.Played(account),now,BrokerMail.ExposedSubject,BrokerMail.ExposedBody);
    }
    private static void ClaimExposure(AccountState account,NativeShadowIdentity identity,long total,long now)
    {
        var ledger=account.NativeJustice;
        if(ledger.Claims.Count>=NativeJusticePolicy.MaximumClaims)
        {
            var evict=ledger.Claims.FindIndex(value=>value.Status!=NativeJustice.Open&&!NativeJustice.Queued(ledger,value.Id)&&!NativeJusticeSummons.Pinned(ledger,value.Id));
            if(evict<0){Log("shadow.exposure.claim-skipped",("reason","claims-full"));return;}
            ledger.Claims.RemoveAt(evict);
        }
        var largest=identity.Debts.OrderByDescending(row=>row.Value).First();var played=NativeNotoriety.Played(account);
        ledger.Sequence=checked(ledger.Sequence+1);
        ledger.Claims.Add(new NativeClaim{Id=ledger.Sequence,Class=NativeJustice.Offence,ClaimantId=largest.FactionId,
            ClaimantName=NativeJustice.ClipName(largest.FactionName.Length>0?largest.FactionName:"Faction "+largest.FactionId.ToString(CultureInfo.InvariantCulture)),
            JurisdictionId=largest.FactionId,System=account.NativeCombat.LastCrime?.FactionId==largest.FactionId?account.NativeCombat.LastCrime.System:(account.NativeSave?.Profile.CurrentSystem??0)&FactionIdentity.SystemMask,
            CrimeType=ExposureCrimeType,Events=1,OpenedPlayed=played,OpenedUtc=now,UpdatedUtc=now,DuePlayed=checked(played+NativeJusticePolicy.OffenceDuePlayed),
            Principal=Math.Min(NativeStationModel.MaximumCredits,total*ExposureClaimPercent/100),Status=NativeJustice.Open});
    }
    internal const string ExposureCrimeType="shadow_exposure";

    private static void Mail(AccountState account,string subject,string body,long now)=>NativeChatCommands.ServerMail(account,subject,body,now);
    private static string Text(double value)=>value.ToString("F2",CultureInfo.InvariantCulture);
    private static void Log(string name,params (string Key,string Value)[] fields)=>
        OfflineDiagnostics.Current?.Write("info","business.combat",name,"Shadow identity.",fields.ToDictionary(field=>field.Key,field=>(string?)field.Value));

    // ---------------------------------------------------------------- live-test questions that are about the client's own state
    /// <summary>LIVE-TEST (spec section 11): a reply that serves legal state while an identity is active. Compare the served row count with the HUD (does a swap or a rejoin refresh it?).</summary>
    internal static void NoteLegalStates(AccountState account,string reply,int rows)
    {
        if(Active(account) is not null)Log("shadow.question.legal",("reply",reply),("rows",rows.ToString(CultureInfo.InvariantCulture)));
    }
    /// <summary>LIVE-TEST (spec section 11): a savegame is served with an empty legalStates while an identity holds debts. After the relog, does the HUD still show Wanted?</summary>
    internal static void NoteRelog(AccountState account)
    {
        if(Active(account) is {Debts.Count:>0} identity)Log("shadow.question.relog",("identityRows",identity.Debts.Count.ToString(CultureInfo.InvariantCulture)),("realRows",account.NativeCombat.Bounties.Count.ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>A new identity on the ship in use (the purchase's own transaction).</summary>
    internal static void Create(AccountState account,long now)
    {
        var ledger=account.NativeShadowBroker??=new();
        var save=NativeStationModel.Current(account);var ship=save.Snapshot.Vessels.Single(value=>value.Id==save.Snapshot.CurrentVesselId);
        var label=save.ShipLabels.GetValueOrDefault(ship.Id);var played=NativeNotoriety.Played(account);
        ledger.NextIdentity=checked(ledger.NextIdentity+1);
        ledger.Identity=new(){Id=ledger.NextIdentity,VesselId=ship.Id,BaselineName=label?.Name??"",BaselineIdent=label?.Ident??"",BaselinePaint=Paint(ship),StartPlayed=played,MarkPlayed=played,LastEventPlayed=played-QuietPlayed};
        Log("shadow.identity.bought",("vesselBound","true"));
    }
}

/// <summary>The temporary ship identity. One at a time, on <see cref="NativeShadowBrokerLedger.Identity"/>.</summary>
public sealed class NativeShadowIdentity
{
    public ulong Id{get;set;}
    public uint VesselId{get;set;}
    /// <summary>The name, ID and paint at purchase: what the cover is compared with.</summary>
    public string BaselineName{get;set;}="";
    public string BaselineIdent{get;set;}="";
    public string BaselinePaint{get;set;}="";
    /// <summary>The meter (0..100) at <see cref="MarkPlayed"/>; decay is computed from there (<see cref="NativeShadowBroker.Meter"/>).</summary>
    public double Suspicion{get;set;}
    public long MarkPlayed{get;set;}
    /// <summary>The cover when <see cref="MarkPlayed"/> was stored (the decay rate).</summary>
    public NativeShadowCover MarkCover{get;set;}
    public long LastEventPlayed{get;set;}
    public long StartPlayed{get;set;}
    /// <summary>What the identity owes, one row per faction; shares the commander's row bound.</summary>
    public List<NativeBounty> Debts{get;set;}=[];
    /// <summary>The last meter events (type and change only).</summary>
    public List<NativeShadowEvent> Events{get;set;}=[];
    internal bool IsValid=>Enum.IsDefined(MarkCover)&&VesselId!=uint.MaxValue&&Id>0&&BaselineName is {Length:<=NativeLiveryServices.MaximumName}&&BaselineIdent is {Length:<=NativeLiveryServices.MaximumIdent}&&BaselinePaint is {Length:<=128}
        &&double.IsFinite(Suspicion)&&Suspicion is >=0 and <=NativeShadowBroker.ExposureLevel
        &&Debts is not null&&Debts.Count<=NativeCombatServices.MaximumBounties&&Debts.All(row=>row is not null&&row.Value is >=0 and <=NativeStationModel.MaximumCredits&&row.FactionName is not null)
        &&Debts.Select(row=>row.FactionId).Distinct().Count()==Debts.Count
        &&Events is not null&&Events.Count<=NativeShadowBroker.MaximumEvents&&Events.All(row=>row is {Kind.Length:>0 and <=32}&&double.IsFinite(row.Delta));
}
public sealed class NativeShadowEvent
{
    public string Kind{get;set;}="";
    public double Delta{get;set;}
    public long Played{get;set;}
}

/// <summary>
/// The shadow identity's inbox mail (subject, body). English (Fable audit 2026-11-12): the mail is stored in the save and shown by the game, whose English
/// font has no Cyrillic glyphs (the Russian text reached English clients as squares), and no language preference is stored for the inbox, so it is
/// written in English as the bank and justice mail are.
/// </summary>
internal static class BrokerMail
{
    internal const string EdgeSubject="Broker: on the edge",EdgeBody="The suspicion meter is above 80. Your cover will soon be blown, and it can no longer be burned.";
    internal const string WatchSubject="Broker: under watch",WatchBody="The suspicion meter is above 50. Keep a lower profile or change your cover.";
    internal const string ExpiredSubject="Broker: cover expired",ExpiredBody="Your cover has run its course. Its debts are gone with it.";
    internal const string BurntSubject="Broker: cover burned",
        BurntBody="Your cover is burned and its debts are gone. Only a payment at Interstellar Factors clears the wanted status in the game.";
    internal const string ExposedSubject="Broker: cover blown",
        ExposedBody="You have been identified. The cover's debts are now yours, and one of the claimants has filed a civil claim.";
}
