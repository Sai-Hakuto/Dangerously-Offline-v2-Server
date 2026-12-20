using System.Globalization;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Host switch and tunables of <c>/carrier support</c>, read from server.json <c>online.carrierSupport</c> (CARRIER-SUPPORT.md). Deliberately no EDO_* variable:
/// a host-level switch of server.json (the same reason as <see cref="JusticeSettings"/>; described in <see cref="Settings.GameSettingsRegistry"/>). Absent or off: the command is refused and nothing else changes.
/// Every value is POLICY.
/// </summary>
/// <param name="Enabled">Off (default): the command answers that the option is off.</param>
/// <param name="TritiumTonnes">Tritium per support call (never less than a same-system <c>/carrier come</c>: the larger of the two is charged).</param>
/// <param name="CooldownSeconds">Time before the next support call; the jump drive keeps its own 290 s post-jump cooldown.</param>
/// <param name="MaxPositionAgeSeconds">The commander's position report may be at most this old (official captures: median upload gap 86 s, 92 % within 300 s); also the
/// limit of every call's arrival pose (<c>/carrier come</c> too), settled from the latest report at the pad lockdown.</param>
/// <param name="SameSystemJump">A call within the carrier's own system (<c>/carrier come</c>, <c>/carrier support</c>, the terminal's two call buttons; not gated by
/// <paramref name="Enabled"/>, which gates support only): on (default), the client is told a normal in-system jump to the arrival point (countdown, pad lockdown,
/// jump); off, the countdown runs on the server only and at its end the carrier moves with a starsystem refresh (<see cref="NativeCarrierJump.Hidden"/>).
/// The off position exists because no official carrier ever jumps to its own body: whether the client plays that jump is unproven (CARRIER-SUPPORT.md 5).</param>
public sealed record CarrierSupportSettings(bool Enabled=false,int TritiumTonnes=CarrierSupportSettings.DefaultTritium,long CooldownSeconds=CarrierSupportSettings.DefaultCooldown,
    long MaxPositionAgeSeconds=CarrierSupportSettings.DefaultMaxPositionAge,bool SameSystemJump=true,bool CombatCover=false)
{
    public const int DefaultTritium=25;
    public const long DefaultCooldown=900,DefaultMaxPositionAge=300;
    public const int MinimumTritium=1,MaximumTritium=2000;
    public const long MinimumCooldown=NativeCarrierManagement.PostJumpCooldown,MaximumCooldown=604_800,MinimumPositionAge=1,MaximumPositionAge=3600;
    public void Validate()
    {
        if(TritiumTonnes is <MinimumTritium or >MaximumTritium||CooldownSeconds is <MinimumCooldown or >MaximumCooldown||MaxPositionAgeSeconds is <MinimumPositionAge or >MaximumPositionAge)
            throw new InvalidDataException("online.carrierSupport: tritiumTonnes must be 1-2000, cooldownSeconds 290-604800, maxPositionAgeSeconds 1-3600.");
    }
}

/// <summary>
/// <c>/carrier support</c> (POLICY, our mod; CARRIER-SUPPORT.md): the personal carrier jumps next to the commander's last reported position within its system. The move itself is
/// <see cref="Relocate"/>'s (<see cref="Move"/>: new instance, stored ships, rebuy berth, tritium, the jump drive cooldown); this file adds the switch, the cost, the position age
/// and a pose that is refused rather than pushed away: a carrier thousands of kilometres from the fight supports nobody.
/// </summary>
internal sealed partial class NativeCarrierManagement
{
    /// <summary>Host switch and tunables (server.json online.carrierSupport); default off.</summary>
    internal CarrierSupportSettings SupportSettings{get;set;}=new();
    /// <summary>Diagnostic route of the support refusals (carrier.owner.refused route); never a client path.</summary>
    internal const string SupportRoute="chat/carrier-support";
    /// <summary>The offset band from the reported position (POLICY): tighter than the 15-30 km of /carrier come, with room for the hull around the reported point.</summary>
    internal const double SupportOffsetMin=5_000,SupportOffsetMax=7_000;
    /// <summary>The arrival line: from the arrival point this far on, away from the commander (POLICY: the "no buildings on the path" margin).</summary>
    internal const double SupportApproach=20_000;
    /// <summary>POLICY: distance from the arrival line to a known structure (megaship, installation, colony hub), and to a small marker (nav beacon, resource site).</summary>
    internal const double SupportStructureClearance=15_000,SupportMarkerClearance=3_000;
    // The 50 km margin covers the offset, approach and structure clearance even for an orbit with unknown direction.
    internal const double SupportLocalMargin=50_000;
    // Lowest observed carrier ratio (see NativeCarrierVendor). Keep normal parking rules for all other jumps.
    internal static double SupportBodyFloor(double radius)=>Math.Max(1.44*radius,radius+SupportLocalMargin);
    internal const int SupportTries=32;
    /// <summary>The last line of the reply: what the server cannot see, and what the carrier will not do.</summary>
    internal const string SupportNotChecked="Not checked (the server does not know them): ships, battle objects, stations on their orbits. The carrier's guns defend the carrier only; it does not attack your enemies.";

    /// <summary>Moves the personal carrier next to the commander, or says why not; see the class comment. Refusals change nothing. Runs inside the dispatch transaction.</summary>
    internal sealed record SupportDistance(string Body,double Current,double Minimum);
    internal SummonOutcome Support(AccountState account,string route=SupportRoute)
    {
        SupportDistance? clearance=null;
        var now=clock();
        if(!SupportSettings.Enabled)return new("refused","Carrier support is switched off on this server (server.json online.carrierSupport.enabled).",Code:"off");
        if(account.NativeFleetCarrier?.Carrier is not {} carrier)return new("refused","You do not own a fleet carrier.",Code:"no-carrier");
        if(account.NativeSave is not {} save)return new("refused","No local commander is loaded.",Code:"no-commander");
        try
        {
            var fuel=SupportTritium(carrier);
            var system=save.Profile.CurrentSystem;
            if(carrier.SystemAddress!=system)
            {
                // Owner rule 2026-11-13: from another system the call is the normal jump of /carrier come (same rules and timing), marked as a support jump;
                // the pose next to the commander is settled at the pad lockdown (SettleCallPose). A support jump already on its way is reported before the cooldown.
                if(carrier.Jump is {SystemAddress:var to,Support:true} pending&&to==system)return new("en-route",Fuel:pending.Fuel,Where:pending.Arrive);
                // A support route to this system (owner rule 2026-11-13: over 500 ly the call is a route) on its way: reported before the cooldown too.
                if(carrier.Route is {Status:"running" or "scheduled",Call:"support"} supportRoute&&supportRoute.Hops[^1].SystemAddress==system)
                    return new("en-route",Fuel:supportRoute.Hops.Sum(hop=>hop.Tritium),Where:carrier.Jump?.Arrive,Hops:supportRoute.Hops.Count,Route:RouteInfo(carrier,supportRoute,now));
                SupportCooldown(carrier,now,route);
                var marked=SupportUnderway(carrier);
                var called=Call(account,carrier,system,now,route,support:true,minimumFuel:fuel);
                if(called.Kind is "scheduled" or "route"||!marked&&SupportUnderway(carrier))carrier.SupportCooldownUntil=now+SupportSettings.CooldownSeconds;
                return called;
            }
            // The carrier's own system (owner rule 2026-11-13, formerly an instant move the game did not show): the same normal jump, within the system, to a
            // checked point 5-7 km from the commander's reported position; settled again at the pad lockdown.
            if(DockedAtCarrier(account,carrier))return new("aboard");
            if(carrier.Jump is {Support:true} going&&going.SystemAddress==system)return new("en-route",Fuel:going.Fuel,Where:going.Arrive);
            SupportCooldown(carrier,now,route);
            // Owner request 2026-11-16: docked at the colonisation hub, the carrier comes next to the hub (its place is known server-side, so neither flying
            // nor a fresh position report is needed).
            var docked=DockedStructurePlace(account,carrier.Id,system);
            if(docked is null)NotFlying(save,route,"call the carrier support again");
            // Owner rule 2026-11-13: short of Tritium is refused with the numbers (NativeCarrierManagement.CallRules.cs).
            if(CheckCall(account,carrier,system,support:true) is {Code:"fuel"} shortOf)return CallBlocked(shortOf,route);
            var age=account.LastSavegameUploadUnix>0?Math.Max(0,now-account.LastSavegameUploadUnix):long.MaxValue;
            if(docked is null&&age>SupportSettings.MaxPositionAgeSeconds)
                throw Refuse(418,"The server has no fresh report of your position"+(age==long.MaxValue?"":" (the last one is "+age.ToString(CultureInfo.InvariantCulture)+" s old)")
                    +"; the game sends one every minute or two, retry shortly.","stale-position",route);
            var place=docked??SupportPose(account,carrier.Id,carrier.SystemAddress,age,out var code,out var reason,value=>clearance=value)
                ??throw Refuse(418,reason,code,route);
            // Already beside the commander (a hub pose: already at that point): nothing moves, nothing is charged.
            if(place.Pose.Body==carrier.BodyAddress&&carrier.Position is {Length:3}&&(place.Source==ColonyHubKind?place.Pose.Position.SequenceEqual(carrier.Position)
                :Distance(carrier.Position,[save.Snapshot.Location.Position.X,save.Snapshot.Location.Position.Y,save.Snapshot.Location.Position.Z])<=SupportOffsetMax))
                return new("in-place",Pose:place.Source,Where:place.Where);
            var plain=carrier.Jump?.Summon==true&&carrier.Jump.SystemAddress==system;
            var scheduled=Call(account,carrier,system,now,route,support:true,minimumFuel:fuel,here:place);
            if(scheduled.Kind=="scheduled"||plain&&carrier.Jump?.Support==true)carrier.SupportCooldownUntil=now+SupportSettings.CooldownSeconds;
            return scheduled;
        }
        catch(NativeDataException error){return new("refused",error.Message,Code:error.Reason){Clearance=clearance};}
    }

    /// <summary>A support jump is scheduled, or a support call route is under way (its final jump will be one).</summary>
    private static bool SupportUnderway(NativeOwnedCarrier carrier)=>carrier.Jump?.Support==true||carrier.Route is {Status:"running" or "scheduled",Call:"support"};

    /// <summary>The support price: the configured tonnes, never less than a same-system <c>/carrier come</c>. From another system the jump charges the larger of this and its own cost.</summary>
    internal int SupportTritium(NativeOwnedCarrier carrier)=>Math.Max(SupportSettings.TritiumTonnes,FuelCost(carrier,0));

    private static void SupportCooldown(NativeOwnedCarrier carrier,long now,string route)
    {
        if(now<carrier.SupportCooldownUntil)
            throw Refuse(417,"The carrier support crew is standing down: "+(carrier.SupportCooldownUntil-now).ToString(CultureInfo.InvariantCulture)+" s left.","support-cooldown",route);
    }

    /// <summary>
    /// The support pose, or null with a code and a reason. In the commander's frame: the commander clear of the body floor, rings and stars (a frame of a body of unknown size is
    /// refused); the first of <see cref="SupportTries"/> hashed offsets whose arrival point and arrival line keep every known clearance (other carriers 1 ls, structures, markers;
    /// only objects in the commander's frame are comparable). Never pushed away: a place that does not qualify is refused.
    /// </summary>
    internal SummonPlace? SupportPose(AccountState account,ulong id,ulong system,long ageSeconds,out string code,out string reason,Action<SupportDistance>? report=null)
    {
        code="no-anchor";reason="Your position cannot anchor the carrier; fly into open space and retry.";
        // Owner request 2026-11-16: docked at (or flying near) the colonisation hub, next to the hub (StructurePlace), so hauling is short.
        if(HubPlace(account,id,system) is {} hub)return hub;
        if(account.NativeSave is not {OnFoot:null} save||save.Profile.CurrentSystem!=system)return null;
        var frame=save.Snapshot.Location;
        if(AnchorFrameOf(account,system,frame) is not {} facts)return null;
        double[] commander=[frame.Position.X,frame.Position.Y,frame.Position.Z];
        if(!commander.All(double.IsFinite))return null;
        if(frame.FrameFlag){code="surface";reason="You are too close to the surface of "+facts.Name+"; climb into open space and retry.";return null;}
        var starLike=facts.Star||facts.Packed is null&&facts.Index==0;
        if(!starLike&&facts.Radius is null)
        {
            code="body-unknown";reason="The size of "+facts.Name+", the body you are near, is not known, so the arrival point cannot be checked. Use /carrier come.";
            return null;
        }
        var stars=StarClearances(system,facts);
        var frameDistance=facts.Packed?.DistanceFromArrivalLS is {} ls&&double.IsFinite(ls)?ls*NativeCarrierVendor.LightSecond:starLike&&stars.Count>0?0:(double?)null;
        var hazards=SupportHazards(facts,starLike,stars,frameDistance);
        var own=hazards.FirstOrDefault(h=>h.Body==facts.Index);
        bool Clear(double[] at)=>frameDistance is {} fd?NativeCarrierVendor.ClearOf(Magnitude(at),facts.Index,fd,hazards):own==default||Magnitude(at)>=own.Clearance;
        if(!Clear(commander))
        {
            if(own!=default&&Magnitude(commander)<own.Clearance)
                report?.Invoke(new(facts.Name,Magnitude(commander),own.Clearance));
            code=starLike?"star":facts.RingOuter is >0?"ring":"body";
            reason="You are too close to "+facts.Name+(code=="ring"?" or its rings":"")+" for the carrier to arrive safely"+(own!=default?" (it needs "+Km(own.Clearance)+" km from its centre)":"")+".";
            return null;
        }
        if(Station(system,facts,starLike,Magnitude(commander)) is {} station)
        {
            code="station";reason="A station orbits "+station+"; move more than "+Km(SupportLocalMargin)+" km from its orbital distance and retry.";
            return null;
        }
        var obstacles=SupportObstacles(system,id,frame.Address,facts);
        (double Margin,string Name)? blocking=null;
        for(var attempt=0;attempt<SupportTries;attempt++)
        {
            var (offset,rotation)=NativeCarrierVendor.SupportOffset(id,frame.Address,attempt,SupportOffsetMin,SupportOffsetMax);
            var position=commander.Zip(offset,(a,b)=>Math.Round(a+b,1)).ToArray();
            if(Distance(position,commander) is <SupportOffsetMin or >SupportOffsetMax)continue;
            var length=Magnitude(offset);
            var far=position.Zip(offset,(a,b)=>a+b/length*SupportApproach).ToArray();
            if(!Clear(position)||!Clear(far)||own!=default&&LineDistance(position,far,[0,0,0])<own.Clearance)
            {
                code="body";reason="There is no clear arrival point next to you: it would be too close to a body or a star.";
                continue;
            }
            var hit=obstacles.Select(o=>(Margin:o.Clearance-LineDistance(position,far,o.Position),o.Name)).Where(o=>o.Margin>0).OrderByDescending(o=>o.Margin).FirstOrDefault();
            if(hit!=default)
            {
                if(blocking is not {} seen||hit.Margin>seen.Margin)blocking=hit;
                continue;
            }
            return new((frame.Address,position,rotation),"support",
                "about "+Km1(Distance(position,commander))+" km from where your ship last reported ("+ageSeconds.ToString(CultureInfo.InvariantCulture)+" s ago)");
        }
        if(blocking is {} worst){code="obstacle";reason="No clear arrival point next to you: "+worst.Name+" is on the arrival line (clearance short by "+Km1(worst.Margin)+" km).";}
        return null;
    }

    /// <summary>
    /// The bodies a support pose keeps clear of. A star frame or the arrival point: the stars (2 radii). A planet frame: that planet (<see cref="SupportBodyFloor"/>, outside its
    /// rings) only: the frame is the commander's nearest body, and another body's direction is unknown (a moon and its parent share a distance from the arrival star, so a shell
    /// test on it, <see cref="NativeCarrierVendor.ClearOf"/>, would refuse every point near them).
    /// </summary>
    private static List<NativeCarrierVendor.BodyHazard> SupportHazards(AnchorFrame facts,bool starLike,IReadOnlyList<(uint BodyId,double Distance,double Clearance,string Name)> stars,double? frameDistance)
    {
        var hazards=starLike?stars.Select(s=>new NativeCarrierVendor.BodyHazard(s.BodyId,s.Distance,s.Clearance,true)).ToList():[];
        static double Floor(double radius,double? ring)=>Math.Max(SupportBodyFloor(radius),ring is >0?ring.Value+SupportLocalMargin:0);
        if(!facts.Star&&facts.Radius is {} own)hazards.Add(new(facts.Index,frameDistance??0,Floor(own,facts.RingOuter),false));
        return hazards;
    }

    /// <summary>The known objects in the commander's frame with their clearance and a name for the refusal: other carriers, served structures, markers.</summary>
    private List<(double[] Position,double Clearance,string Name)> SupportObstacles(ulong system,ulong id,ulong frame,AnchorFrame facts)
    {
        var found=new List<(double[] Position,double Clearance,string Name)>();
        static bool Usable(double[] at)=>at is {Length:3}&&at.All(double.IsFinite);
        foreach(var (body,position) in Present(system,id))if(body==frame&&Usable(position))found.Add((position,NativeCarrierVendor.CarrierSeparation,"another fleet carrier"));
        IReadOnlyList<(ulong Body,double[] Position)> served=[];
        try{served=ServedObjects?.Invoke(system)??[];}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        foreach(var (body,position) in served)if(body==frame&&Usable(position))found.Add((position,SupportStructureClearance,"a known structure (megaship, installation or colony hub)"));
        foreach(var marker in NativeCarrierVendor.Markers(system,MarkerSource,facts.Sites))
            if(marker.Anchor==frame&&double.IsFinite(marker.X)&&double.IsFinite(marker.Y)&&double.IsFinite(marker.Z))found.Add(([marker.X,marker.Y,marker.Z],SupportMarkerClearance,"a navigation marker"));
        return found;
    }

    /// <summary>
    /// Station distance is measured from the arrival star. A shared planet parent alone gives no distance to the station.
    /// </summary>
    private string? Station(ulong system,AnchorFrame facts,bool starLike,double from)
    {
        if(!starLike||facts.Sites?.Orbital is not {} stations||
            (facts.Index!=facts.Sites.MainStar&&facts.Packed?.DistanceFromArrivalLS!=0))return null;
        foreach(var (market,orbital) in stations)
        {
            if(orbital.BodyId!=facts.Index)continue;
            if(StationDistance(system,market) is {} ls&&Math.Abs(from-ls*NativeCarrierVendor.LightSecond)<SupportLocalMargin)return facts.Name;
        }
        return null;
    }

    private static double Distance(double[] a,double[] b)=>Math.Sqrt(a.Zip(b,(x,y)=>(x-y)*(x-y)).Sum());
    /// <summary>The shortest distance from <paramref name="point"/> to the segment <paramref name="a"/>-<paramref name="b"/>.</summary>
    private static double LineDistance(double[] a,double[] b,double[] point)
    {
        var d=a.Zip(b,(x,y)=>y-x).ToArray();var square=d.Sum(v=>v*v);
        var t=square<=0?0:Math.Clamp(point.Zip(a,(x,y)=>x-y).Zip(d,(x,y)=>x*y).Sum()/square,0,1);
        return Distance(a.Zip(d,(x,y)=>x+t*y).ToArray(),point);
    }
    private static string Km(double metres)=>(metres/1000).ToString("#,0",CultureInfo.InvariantCulture);
    private static string Km1(double metres)=>(metres/1000).ToString("0.#",CultureInfo.InvariantCulture);
}
