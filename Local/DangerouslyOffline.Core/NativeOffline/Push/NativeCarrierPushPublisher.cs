using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The commander's own carrier as the official server pushes a carrier (EDO_PUSH; PUSH-CHANNEL.md 6): bodysiteInstanceUpdate, carrierUpdated
/// and systemDataChanged, to a commander in the system concerned.
/// <para>EVIDENCE (official ride with plaintext pushes, capture 20261101-000606 + LogChat netLog; times in server time): every push is routed by
/// root "cmd" and goes to the system channel of the system it concerns. The origin observers got: at a schedule (pending) bodysiteInstanceUpdate
/// form A {systemAddress, body_site_id, instance_id, arrival, departure} at the root, then carrierUpdated {fleetCarrierId, fleetCarrier:{location:
/// {current:{...}}}}; at confirmed (about T-560) carrierUpdated then form A; at about T-138 form A with "processing" and form A with
/// "processed" in the same second, no carrierUpdated; nothing at T. A cancel is form B {"current":{..., arrival}} without departure (no
/// "cancelled" state string). Destination observers of an incoming carrier got arrival-only pushes (processing, processed at about T-138;
/// "success" at about T+45) each with a carrierUpdated patch, and after the jump systemDataChanged for the destination. That observer was not the
/// owner; here only the owner can be in the destination, so its patches follow the owner view (see <see cref="Incoming"/>).</para>
/// <para>EVIDENCE (client 334925): 2383740 reads the location from "current" when it is an object, else from the root; systemAddress must equal the
/// client's current system; body_site_id + instance_id select the record (an unknown instance calls the system refresh, INFERENCE); a push without
/// an object departure clears the armed departure. 1450F40 (carrierUpdated) reads root fleetCarrierId as a number and merges the patch through the
/// fleetcarrier/info parser 145BE20. 1C5FE70 (systemDataChanged) re-requests a cached starsystem document whose lastChanged is older.</para>
/// <para>Departure states follow <see cref="NativeCarrierManagement.DepartureState"/> (pending, confirmed below 600 s, processed at 138 s); the
/// docked owner is served like any observer (it rides along, NativeCarrierManagement.Advance) and gets the arrival in the new system after the lazy
/// jump. INFERENCE (no official sample): a commander left in the departure system gets the departed instance once more with its departure at
/// "success" (census: past instances keep "success"; selector 34749C0 hides a record at 5 whose departure has passed), then the location patch
/// with the new location and systemDataChanged for the departure system (live v34: without them the maps kept showing the carrier).</para>
/// <para>In-system jump (NativeCarrierManagement.Schedule; no official push sample): the destination is the commander's own system, so the
/// incoming and withdrawn pushes never apply (the commander is in the carrier's system) and no "departed" push is sent (the commander is not
/// left behind; INFERENCE: selector 34749C0 hides the old record at 5 once its departure passed). The schedule and state pushes are as for any
/// jump; the executed jump changes the instance, so the arrival trio follows (parked location at the new body, the patch, one systemDataChanged).
/// The comms channel stays on the same system (no PART/JOIN).</para>
/// <para>POLICY: the data authority caches the plan inside its dispatch (<see cref="Observe"/>, no push there) and hands it over after the
/// transaction committed (<see cref="Commit"/>); the hub's 5 s timer only re-evaluates the cached plan (<see cref="Tick"/>): it never reads or
/// writes the store. A completed jump is executed lazily by the next dispatch, so the arrival pushes lag until then. Not copied (cosmetic): the
/// official repeats of an unchanged pending pair (seen at four times during one pending phase).</para>
/// </summary>
internal sealed class NativeCarrierPushPublisher(OfflinePushHub hub,Func<long> clock)
{
    internal const string MessageName="bodysiteInstanceUpdate",CarrierUpdatedName="carrierUpdated",SystemDataChangedName="systemDataChanged";
    /// <summary>Withheld: the docked owner's session load window (NativeCarrierManagement.WithholdsStarsystemDeparture): no departure push meanwhile.</summary>
    internal sealed record Plan(NativeSyntheticPlayers.CarrierView View,string SystemKey,ulong CommanderSystem,bool Docked,bool Withheld=false);
    private readonly object gate=new();
    private Plan? pending,committed;
    private bool pendingSet;
    private string? last;
    private NativeSyntheticPlayers.Departure? lastDeparture;
    private (ulong Id,ulong System,int Instance)? lastPlace;
    private Plan? lastPlan;
    /// <summary>The incoming-carrier phase last seen (departure time, destination, new instance, IncomingState): pushes to a commander in the destination.</summary>
    private string? lastIncoming;
    /// <summary>The departure and incoming phase behind <see cref="lastIncoming"/> (null phase: not listed in the destination).</summary>
    private NativeSyntheticPlayers.Departure? lastIncomingDeparture;
    private string? lastIncomingState;
    /// <summary>
    /// A departure push the client did not get (hub.Push false: no registered comms session, e.g. before the login or during a reconnect), or a
    /// fresh comms login (<see cref="Resend"/>): the current departure is pushed again (reason "resend") at the next evaluation that can reach the
    /// client. Cleared only by a delivered departure push, or when no departure is left to send. Why: a lost bucket push is recovered by the
    /// client's bodysite/state poll, but a record without a departure timestamp (a load from the withheld starsystem document, a missed
    /// "scheduled") is never polled (tick 2385920), so only a push can arm it.
    /// </summary>
    private bool owed;
    /// <summary>Test seam: the payloads pushed (or attempted), in order; Name is the push message name.</summary>
    internal List<(string Reason,string Payload,bool Delivered,string Name)> History{get;}=[];
    /// <summary>Payload renderer (test seam for a forced fault; defaults to <see cref="Payload"/>).</summary>
    internal Func<Plan,NativeSyntheticPlayers.Departure?,string> Render{get;set;}=Payload;

    /// <summary>Inside the data authority's transaction: caches the owned carrier's in-world plan (null without a carrier). Pushes nothing.</summary>
    /// <param name="withheld">The starsystem departure is withheld (docked owner's load window): departure pushes wait until it lifts, then the
    /// current state is pushed once (reason "rearm"), since the client record has no departure from that load.</param>
    internal void Observe(AccountState account,long now,bool withheld=false)
    {
        Plan? plan=null;
        try
        {
            // POLICY (two owned carriers: personal and squadron): the plan follows one carrier, the one the commander is aboard, else the personal
            // carrier, else the squadron carrier. The other carrier's states reach the client by its documents and bodysite/state polls only.
            if((NativeCarrierManagement.Aboard(account)??account.NativeFleetCarrier?.Carrier??account.NativeFleetCarrier?.SquadronCarrier) is {} carrier
                &&NativeCarrierVendor.OwnedView(account,carrier,now) is {} view)
                plan=new(view,NativeCarrierManagement.SystemKey(account,view.System),account.NativeSave?.Profile.CurrentSystem??0,
                    NativeCarrierManagement.DockedAtCarrier(account,carrier),withheld);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            // POLICY: runs inside every data call while EDO_PUSH is live; a publisher fault must never fail the route. The plan is left unchanged.
            OfflineDiagnostics.Current?.Write("error","push.carrier","push.carrier.observe.failed","Owned carrier push plan could not be built.",exception:error);
            return;
        }
        lock(gate){pending=plan;pendingSet=true;}
    }
    /// <summary>
    /// Inside the data authority's transaction: caches the plan of a visitor carrier (the NPC shuttle carrier the commander is aboard,
    /// NativeNpcCarriers; its departure is <see cref="NativeSyntheticPlayers.CarrierView.Next"/>), or null when the commander is aboard none.
    /// The same pushes as for the owned carrier follow (schedule, confirmed, processing/processed, the arrival trio after the ride).
    /// </summary>
    internal void ObserveView(NativeSyntheticPlayers.CarrierView? view,string systemKey,ulong commanderSystem,bool docked,bool withheld=false)
    {
        var plan=view is null?null:new Plan(view,systemKey,commanderSystem,docked,withheld);
        lock(gate){pending=plan;pendingSet=true;}
    }
    /// <summary>After the transaction committed: the cached plan becomes current and a change is pushed at once.</summary>
    /// <remarks>POLICY: runs after the data call's state is durable; a publisher fault is logged (push.carrier.commit.failed) and never fails
    /// that call. The signature is already advanced, so a faulting change is not retried on every call.</remarks>
    internal void Commit()
    {
        try{lock(gate){if(!pendingSet)return;committed=pending;pending=null;pendingSet=false;Evaluate(clock(),"dispatch");}}
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("error","push.carrier","push.carrier.commit.failed","Owned carrier push could not be evaluated after the commit.",exception:error);}
    }
    /// <summary>Hub timer: re-evaluates the committed plan's departure bucket at the current time (faults are logged by the hub tick).</summary>
    internal void Tick(){lock(gate)Evaluate(clock(),"timer");}
    /// <summary>
    /// A comms login completed (OfflinePushHub.ObserveLoginPut, first PUT of a session; called outside the hub's lock): the current departure is
    /// owed to the new session. Only sets the flag; the next <see cref="Commit"/> or <see cref="Tick"/> pushes (never from inside a data call).
    /// </summary>
    internal void Resend(){lock(gate)owed=true;}
    /// <summary>Test seam: a departure push is owed.</summary>
    internal bool Owed{get{lock(gate)return owed;}}

    private void Evaluate(long now,string source)
    {
        if(committed is not {} plan){last=null;lastDeparture=null;lastPlace=null;lastPlan=null;lastIncoming=null;lastIncomingDeparture=null;lastIncomingState=null;return;}
        var view=plan.View;var departure=Next(view);
        var state=departure is null?null:NativeCarrierManagement.DepartureState(departure.Timestamp,now);
        // The destination system, body and pose are part of it, so a new destination inside the same minute and bucket is pushed too: a call jump's arrival
        // pose is settled again at the pad lockdown (NativeCarrierManagement.SettleCallPose) and the client draws the carrier where its departure record says.
        var signature=string.Join('|',view.Id,view.System,view.Instance,departure?.Timestamp.ToString(CultureInfo.InvariantCulture)??"-",state??"-",
            departure?.System.ToString(CultureInfo.InvariantCulture)??"-",departure?.BodyAddress.ToString(CultureInfo.InvariantCulture)??"-",Pose(departure),plan.Withheld?"withheld":"-");
        var incomingState=departure is null?null:NativeCarrierManagement.IncomingState(departure.Timestamp,now);
        var incoming=departure is null?null:string.Join('|',departure.Timestamp,departure.System,departure.Instance,incomingState??"-",Pose(departure));
        var place=(view.Id,view.System,view.Instance);
        // Another owned carrier became the followed one (boarded the other carrier): a new baseline, never a push derived from the other carrier.
        if(lastPlan is {} followed&&followed.View.Id!=view.Id)last=null;
        if(last is null)
        {
            last=signature;lastDeparture=departure;lastPlace=place;lastPlan=plan;lastIncoming=incoming;lastIncomingDeparture=departure;lastIncomingState=incomingState;
            Write("debug","baseline","Owned carrier push baseline taken (the client read the carrier's starsystem document at session load).",Fields(view,state,source));
            return;
        }
        if(incoming!=lastIncoming)
        {
            var (goneDeparture,goneState)=(lastIncomingDeparture,lastIncomingState);
            lastIncoming=incoming;lastIncomingDeparture=departure;lastIncomingState=incomingState;
            // The destination listing vanished without the jump (a cancel, an abandoned jump, a new destination): see Withdrawn.
            if(goneDeparture is not null&&goneState is not null&&lastPlace==place
                &&(departure is null||departure.System!=goneDeparture.System||departure.Instance!=goneDeparture.Instance))
                Withdrawn(plan,goneDeparture,now,source);
            else Incoming(plan,departure,incomingState,source);
        }
        if(signature==last){if(owed)Resend(plan,departure,state,source);return;}
        var moved=lastPlace!=place;
        var cancelled=!moved&&departure is null&&lastDeparture is not null;
        var rearm=!moved&&departure is not null&&lastPlan is {Withheld:true}&&!plan.Withheld;
        var rescheduled=departure is not null&&(lastDeparture is null||lastDeparture.Timestamp!=departure.Timestamp||lastDeparture.System!=departure.System
            ||lastDeparture.BodyAddress!=departure.BodyAddress||Pose(lastDeparture)!=Pose(departure));
        var reason=moved?"arrival":departure is null?(cancelled?"cancelled":"changed"):rearm?"rearm":rescheduled?"scheduled":"state";
        var (before,gone)=(lastPlan,lastDeparture);
        last=signature;lastDeparture=departure;lastPlace=place;lastPlan=plan;
        var fields=Fields(view,departure is null?null:state,source);fields["reason"]=reason;fields["docked"]=plan.Docked?"true":"false";
        if(moved&&before is not null&&gone is not null&&before.View.Id==view.Id&&plan.CommanderSystem==before.View.System&&plan.CommanderSystem!=view.System)
        {
            // The observer left behind in the departure system: the departed instance with its departure at "success" (see the class remarks).
            Send("departed",MessageName,Render(before,gone with{State="success"}),Fields(before.View,"success",source));
            // Live v34: the owner left behind still saw the carrier on the maps. INFERENCE (no official sample of an owner left behind): the location
            // patch merges into the owner's fleetcarrier/info (1450F40 -> 145BE20, not filtered by the current system like 2383740), and
            // systemDataChanged for the departure system (lastChanged = now) makes 1C5FE70 re-read its starsystem document without the carrier.
            Send("departed",CarrierUpdatedName,LocationPatch(view.Id,Current(plan,null)),fields);
            Send("departed",SystemDataChangedName,SystemDataChanged(before.View.System,now),
                new(fields){["departureSystem"]=before.View.System.ToString(CultureInfo.InvariantCulture)});
            return;
        }
        if(plan.Withheld&&!moved)
        {
            // POLICY: the docked owner's session is loading; its client record gets no departure until the window closes (then "rearm").
            Write("debug","withheld","Owned carrier change not pushed: the docked owner's session load window is open.",fields);
            return;
        }
        if(plan.CommanderSystem!=view.System)
        {
            // EVIDENCE: 2383740 ignores a location whose systemAddress is not the client's current system; the official pushes go to that system's
            // channel only. The client reads the documents on entry.
            fields["commanderSystem"]=plan.CommanderSystem.ToString(CultureInfo.InvariantCulture);
            Write("debug","skip","Owned carrier change not pushed: the commander is in another system.",fields);
            return;
        }
        switch(reason)
        {
            case "cancelled":
                // EVIDENCE (official ride): a cancel is form B, {"current":{systemAddress, body_site_id, instance_id, arrival}} without departure;
                // 2383740 then clears the armed departure (no departure object = idle, no time). No carrierUpdated.
                Send(reason,MessageName,Cancel(plan),fields);owed=false;
                break;
            case "arrival":
                // The carrier moved into the commander's system (the docked owner rode along): the parked location (arrival only), the location patch,
                // then systemDataChanged (EVIDENCE: the official server sent it for the destination after the jump; the client then re-reads starsystem).
                Send(reason,MessageName,Render(plan,null),fields);
                Send(reason,CarrierUpdatedName,LocationPatch(view.Id,Current(plan,null)),fields);
                Send(reason,SystemDataChangedName,SystemDataChanged(view.System,view.Version),fields);
                owed=false;
                break;
            case "scheduled":
                // EVIDENCE (official ride): a (new) plan = bodysiteInstanceUpdate, then the carrierUpdated location patch.
                owed=!Send(reason,MessageName,Render(plan,departure! with{State=state!}),fields);
                Send(reason,CarrierUpdatedName,LocationPatch(view.Id,Current(plan,departure with{State=state!})),fields);
                break;
            case "state" when state=="confirmed":
                // EVIDENCE (official ride): at confirmed the carrierUpdated patch came first, then bodysiteInstanceUpdate.
                Send(reason,CarrierUpdatedName,LocationPatch(view.Id,Current(plan,departure! with{State=state})),fields);
                owed=!Send(reason,MessageName,Render(plan,departure with{State=state}),fields);
                break;
            case "state" when state=="processed":
                // EVIDENCE (official ride): processing and processed in the same second, bodysiteInstanceUpdate only (no carrierUpdated).
                Send(reason,MessageName,Render(plan,departure! with{State="processing"}),new(fields){["departureState"]="processing"});
                owed=!Send(reason,MessageName,Render(plan,departure with{State=state}),fields);
                break;
            default:
                // rearm, a pending state after a withheld load, or a departure that vanished without a cancel (form A without departure clears it).
                owed=!Send(reason,MessageName,Render(plan,departure is null?null:departure with{State=state!}),fields)&&departure is not null;
                break;
        }
    }

    /// <summary>
    /// The incoming carrier, seen by a commander in its destination system before the jump executes (EVIDENCE, official arrival of a second carrier
    /// in capture 20261101-000606): at the processed edge two arrival-only bodysiteInstanceUpdate pushes (processing, processed) then the
    /// carrierUpdated patch with its current (origin) location and processed departure; at the arrival "success" (T+45) an arrival-only push with
    /// "success" and the patch with the new location. POLICY (owner parity): the processed patch carries the owner view's "confirmed", and the
    /// success patch is not sent (the executed jump's "arrival" pushes it), because these patches land on the owner's own info record. Arrival-only = {systemAddress: destination, body_site_id, instance_id: the new instance,
    /// arrival: the destination record}; the destination starsystem lists the same instance from the confirmed phase (NativeCarrierVendor.Site).
    /// </summary>
    private void Incoming(Plan plan,NativeSyntheticPlayers.Departure? departure,string? incomingState,string source)
    {
        if(departure is null||incomingState is not("processed" or "success"))return;
        var view=plan.View;
        if(plan.Withheld||plan.CommanderSystem!=departure.System||plan.CommanderSystem==view.System)return;
        var fields=Fields(view,incomingState,source);fields["reason"]="incoming";fields["arrivalState"]=incomingState;
        if(incomingState=="processed")
        {
            Send("incoming",MessageName,ArrivalOnly(view.Id,departure with{State="processing"}),new(fields){["arrivalState"]="processing"});
            Send("incoming",MessageName,ArrivalOnly(view.Id,departure with{State="processed"}),fields);
            // The patch reaches the OWNER's own info record here (only the owner can be in the destination on this server; the official observer was
            // not the owner), so it carries the owner view's departure state: "processed" stays "confirmed" (OwnerDepartureState), as info serves.
            Send("incoming",CarrierUpdatedName,LocationPatch(view.Id,Current(plan,departure with{State=NativeCarrierManagement.OwnerDepartureState("processed")})),fields);
        }
        else
        {
            // Arrival-only "success" only: the owner's location patch waits for the executed jump (the "arrival" reason), since info, fleetcarrier/system
            // and bodysite/state still serve the origin with the departure until then and the next info read would flip a patched location back.
            Send("incoming",MessageName,ArrivalOnly(view.Id,departure with{State="success"}),fields);
        }
    }

    /// <summary>
    /// The incoming listing of the old destination was withdrawn before the jump (cancel, abandoned jump, new destination): a commander there holds
    /// an incoming record that bodysite/state now answers 404 (final for the client's poll loop) and no other push corrects. POLICY: push
    /// systemDataChanged for that system (lastChanged = now; EVIDENCE 1C5FE70 re-requests a cached starsystem document with an older lastChanged),
    /// so the client re-reads the document, which no longer lists the carrier. No official sample of this case.
    /// </summary>
    private void Withdrawn(Plan plan,NativeSyntheticPlayers.Departure gone,long now,string source)
    {
        if(plan.Withheld||plan.CommanderSystem!=gone.System||plan.CommanderSystem==plan.View.System)return;
        var fields=Fields(plan.View,null,source);fields["reason"]="withdrawn";fields["destination"]=gone.System.ToString(CultureInfo.InvariantCulture);
        Send("withdrawn",SystemDataChangedName,SystemDataChanged(gone.System,now),fields);
    }

    /// <summary>The owed departure (see <see cref="owed"/>), when it can reach the client: rendered with the state at send time.</summary>
    private void Resend(Plan plan,NativeSyntheticPlayers.Departure? departure,string? state,string source)
    {
        var view=plan.View;
        if(departure is null){owed=false;return;}   // nothing to arm (parked, cancelled or moved: those pushes carry no departure)
        if(plan.Withheld||plan.CommanderSystem!=view.System)return;   // kept until the window lifts or the commander is back
        if(!hub.CanPush)return;   // no registered session: kept (no warning every 5 s); the login's Resend() follows anyway
        var fields=Fields(view,state,source);fields["reason"]="resend";
        if(Send("resend",MessageName,Render(plan,departure with{State=state!}),fields))owed=false;
    }

    /// <summary>Pushes one message, records it (test seam) and logs push.carrier.push / .push.updated / .push.systemdata.</summary>
    private bool Send(string reason,string name,string payload,Dictionary<string,string?> fields)
    {
        var delivered=hub.Push(name,payload);
        if(History.Count<256)History.Add((reason,payload,delivered,name));
        var log=new Dictionary<string,string?>(fields){["reason"]=reason,["delivered"]=delivered?"true":"false"};
        var (eventName,what)=name switch{CarrierUpdatedName=>("push.updated","carrierUpdated"),SystemDataChangedName=>("push.systemdata","systemDataChanged"),
            _=>("push","bodysiteInstanceUpdate")};
        Write(delivered?"info":"warning",eventName,delivered?what+" pushed for the owned carrier.":what+" not delivered (no logged-in comms session).",log);
        return delivered;
    }

    /// <summary>
    /// The carrier location as the client's location parser reads it: {systemAddress, body_site_id, instance_id, arrival, departure?} (the
    /// fleetcarrier/system location's current, rendered by <see cref="NativeSyntheticPlayers.WriteLocation"/>; departure omitted when none).
    /// </summary>
    internal static JsonObject Current(Plan plan,NativeSyntheticPlayers.Departure? departure)
    {
        var view=plan.View.Owner is {} owner?plan.View with{Owner=owner with{Departure=departure}}:plan.View with{Next=departure};
        var document=NativeSyntheticPlayers.Render(writer=>{writer.WriteStartObject();NativeSyntheticPlayers.WriteLocation(writer,view,plan.SystemKey,inWorld:true);writer.WriteEndObject();});
        var current=JsonNode.Parse(document)!["location"]!["current"]!.AsObject();
        current.Parent!.AsObject().Remove("current");
        if(current["departure"] is null)current.Remove("departure");
        return current;
    }

    /// <summary>
    /// bodysiteInstanceUpdate form A (EVIDENCE, official ride): the location members at the root,
    /// {systemAddress, body_site_id, instance_id, arrival, departure?}, the departure omitted when none (2383740 reads the root when there is no
    /// "current" object).
    /// </summary>
    internal static string Payload(Plan plan,NativeSyntheticPlayers.Departure? departure)=>Current(plan,departure).ToJsonString();
    /// <summary>The carrier's scheduled departure: the owner view's, else a visitor carrier's (NPC shuttle carriers).</summary>
    private static NativeSyntheticPlayers.Departure? Next(NativeSyntheticPlayers.CarrierView view)=>view.Owner?.Departure??view.Next;
    /// <summary>The destination pose of a departure for the signatures (round-trip text; "-" without one).</summary>
    private static string Pose(NativeSyntheticPlayers.Departure? departure)
        =>departure is null?"-":string.Join(',',departure.Position.Concat(departure.Rotation).Select(v=>v.ToString("R",CultureInfo.InvariantCulture)));

    /// <summary>bodysiteInstanceUpdate form B, the cancel (EVIDENCE, official ride): {"current":{systemAddress, body_site_id, instance_id, arrival}}.</summary>
    internal static string Cancel(Plan plan)=>new JsonObject{["current"]=Current(plan,null)}.ToJsonString();

    /// <summary>An arrival-only location {systemAddress, body_site_id, instance_id, arrival} of the destination record (EVIDENCE, official arrivals).</summary>
    internal static string ArrivalOnly(ulong carrierId,NativeSyntheticPlayers.Departure arrival)
    {
        var document=NativeSyntheticPlayers.Render(writer=>{writer.WriteStartObject();NativeSyntheticPlayers.WriteDeparture(writer,"arrival",arrival,arrival.State);writer.WriteEndObject();});
        return new JsonObject{["systemAddress"]=arrival.System,["body_site_id"]=carrierId,["instance_id"]=arrival.Instance,
            ["arrival"]=JsonNode.Parse(document)!["arrival"]!.DeepClone()}.ToJsonString();
    }

    /// <summary>
    /// carrierUpdated (EVIDENCE, official ride): a partial patch of the fleetcarrier/info document, {fleetCarrierId: integer,
    /// fleetCarrier:{location:{current:{...}}}}. 1450F40 reads root fleetCarrierId with the numeric getter and runs the info parser 145BE20 on
    /// the root, so only the location of that carrier's info object changes.
    /// </summary>
    internal static string LocationPatch(ulong carrierId,JsonObject current)
        =>new JsonObject{["fleetCarrierId"]=carrierId,["fleetCarrier"]=new JsonObject{["location"]=new JsonObject{["current"]=current}}}.ToJsonString();

    /// <summary>
    /// The carrierUpdated location patch with the scheduled departure, sent after a call from another system commits (<c>/carrier come</c>, <c>/carrier support</c>,
    /// and the terminal's POST carrier/come and carrier/support; CHAT-COMMANDS.md). Null when the owned view cannot be built; a fault building it is logged and
    /// skips the push only (the call itself stands).
    /// </summary>
    internal static (string Name,string Payload)? ScheduledJumpPatch(AccountState account,NativeOwnedCarrier carrier,long now)
    {
        try
        {
            // A hidden call jump (NativeCarrierJump.Hidden) is not served, so nothing is pushed for it.
            if(carrier.Jump is {Hidden:true}||NativeCarrierVendor.OwnedView(account,carrier,now) is not {} view)return null;
            return (CarrierUpdatedName,LocationPatch(view.Id,Current(new(view,NativeCarrierManagement.SystemKey(account,view.System),account.NativeSave?.Profile.CurrentSystem??0,false),
                view.Owner?.Departure)));
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("error","chat","chat.push.payload.failed","carrierUpdated payload could not be built after a carrier call.",exception:error);
            return null;
        }
    }

    /// <summary>
    /// systemDataChanged (EVIDENCE, official ride: {"systemAddress":"&lt;decimal string&gt;","lastChanged":&lt;unix&gt;}, sent for the destination after
    /// the jump; EVIDENCE handler 1C5FE70 re-requests a cached starsystem document whose lastChanged is older). lastChanged = the carrier's served
    /// version, which the starsystem document's lastChanged follows (NativeCarrierVendor.Site Placed).
    /// </summary>
    internal static string SystemDataChanged(ulong system,long lastChanged)
        =>new JsonObject{["systemAddress"]=system.ToString(CultureInfo.InvariantCulture),["lastChanged"]=lastChanged}.ToJsonString();

    /// <summary>
    /// systemDataChanged in the form the client's handler acts on (development; EVIDENCE, static, research beacon-refresh-334925.md):
    /// 1C5FE70 reads <c>systemAddress</c> with the u64 getter 4C0FEE0 → 4C0F300, which accepts only JSON number nodes (types 3 and 7); the
    /// parser (4C12100) makes every quoted value a string node (type 4), so the official quoted form reads 0, the starsystem cache lookup
    /// (+0x170) misses and nothing is re-read (live run d3e5494d: delivered, no GET starsystem). With a JSON integer the handler compares the
    /// cached document's lastChanged with ours and, when it is older, calls 1C29850 → 1C5B000, which queues GET starsystem with
    /// cachedTimeStamp (request object 1C0C430). Used for placement and reveal announcements; the carrier pushes keep the official quoted form
    /// (<see cref="SystemDataChanged"/>; a follow-up).
    /// </summary>
    internal static string SystemDataChangedRefresh(ulong system,long lastChanged)
        =>new JsonObject{["systemAddress"]=system,["lastChanged"]=lastChanged}.ToJsonString();

    private static Dictionary<string,string?> Fields(NativeSyntheticPlayers.CarrierView view,string? state,string source)=>new()
    {
        ["carrierId"]=view.Id.ToString(CultureInfo.InvariantCulture),["system"]=view.System.ToString(CultureInfo.InvariantCulture),
        ["instance"]=view.Instance.ToString(CultureInfo.InvariantCulture),["departureState"]=state,["source"]=source,
        ["departureUnix"]=Next(view)?.Timestamp.ToString(CultureInfo.InvariantCulture)
    };
    private static void Write(string level,string name,string message,Dictionary<string,string?> fields)
        =>OfflineDiagnostics.Current?.Write(level,"push.carrier","push.carrier."+name,message,fields);
}
