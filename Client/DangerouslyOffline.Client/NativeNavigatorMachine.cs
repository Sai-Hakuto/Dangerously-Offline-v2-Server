using System.Globalization;

namespace DangerouslyOffline.Client;

public enum NavigatorState{Disarmed,Idle,Countdown,Running,Paused,Arrived,Aborted,DryDone}
/// <summary>What became of one press: delivered; not delivered because the game was not in front (pressed again when it is); failed (SendInput refused it,
/// the key ledger could not be written, or the action has no key): three failures in a row abort the run.</summary>
public enum NavigatorPressResult{Delivered,NotForeground,Failed}

/// <summary>One key press of a macro: the binds action, how long it is held and the pause after it.</summary>
public sealed record NavigatorPress(string Action,int HoldMs=NavigatorMachine.DefaultHoldMs,int GapMs=NavigatorMachine.DefaultGapMs);

/// <summary>
/// One step of a plan: its keys (pressed in order), what confirms it (<see cref="Confirm"/>, evaluated by <see cref="NavigatorMachine"/>), the timeout
/// counted from the last key, the tries (the keys are pressed again after <see cref="RetryMs"/> without a confirmation) and an optional nudge (one key pressed
/// once when the confirmation has not come after <see cref="NudgeAfterMs"/>).
/// </summary>
public sealed record NavigatorStep(string Id,IReadOnlyList<NavigatorPress> Keys,string Confirm,long TimeoutMs,int Tries=1,long RetryMs=0,
    string? Nudge=null,long NudgeAfterMs=0)
{
    /// <summary>The dry-run row text: keys, confirmation, timeout.</summary>
    public string Describe()=>(Keys.Count==0?"no key":string.Join(",",Keys.Select(k=>k.Action)))+" -> "+Confirm+" <= "+(TimeoutMs/1000).ToString(CultureInfo.InvariantCulture)+" s"
        +(Tries>1?" x"+Tries.ToString(CultureInfo.InvariantCulture):"")+(Nudge is null?"":" (nudge "+Nudge+" after "+(NudgeAfterMs/1000).ToString(CultureInfo.InvariantCulture)+" s)");
}

/// <summary>What the host must do now: press one key (it holds it, releases it and calls <see cref="NavigatorMachine.Pressed"/>), or nothing.</summary>
public readonly record struct NavigatorCommand(NavigatorPress? Press)
{
    public static NavigatorCommand None=>default;
}

/// <summary>
/// The inputs of one tick. <paramref name="LastPlayerInputAt"/>: the host clock of the last PHYSICAL input (keyboard or mouse not injected, a joystick
/// that moved; 0 = none); <paramref name="Foreground"/>: the game window is the foreground window; <paramref name="LastPollOkAt"/>: the last good server poll.
/// <paramref name="TerminalOpen"/>: the EDO terminal overlay holds the game's input now (ReShade blocks the game's input while it is open, so a key pressed
/// then would drive the terminal, and the player's clicks and keys in it are no flight input); <paramref name="TerminalClosedAt"/>: the host clock when it
/// was last seen closing (0 = never open). An add-on without the overlay-input stamp reports neither (the old behaviour).
/// <paramref name="LastStickInputAt"/>: the host clock of the last joystick, HOTAS or gamepad movement. Kept apart because ReShade's input block covers the
/// keyboard and the mouse only: a stick flies the ship even while the terminal is open, so it always takes the helm.
/// </summary>
public readonly record struct NavigatorInputs(long Now,NavigatorStatus Status,IReadOnlyList<NavigatorEvent> Events,long LastPlayerInputAt,bool Foreground,
    long LastPollOkAt,NavigatorIntent? Intent,bool TerminalOpen=false,long TerminalClosedAt=0,long LastStickInputAt=0);

/// <summary>The station, carrier or settlement the journal last put the ship next to (name as the journal wrote it, market id when known).</summary>
public sealed record NavigatorNear(string Name,ulong MarketId);

/// <summary>
/// The navigator's step machine (spec 4.3, 4.6; phase 1: the current system only). Pure: the host feeds Status.json, journal events, the player-input clock,
/// the foreground and the server's intent; the machine answers with at most one key to press. Every step is one macro, one confirmation, one timeout;
/// nothing retries except the docking request (3 tries, 15 s apart) and the nav-panel search (2 passes). Any abort hands the helm back at once (no key
/// after a player input, an attack, an interdiction or a lost foreground; one throttle-zero key after a machine failure such as a timeout).
/// <para>Rows: every decision is reported through the log callback (event name + fields), never with a commander name, FID, credits or a raw file line.</para>
/// </summary>
public sealed class NavigatorMachine
{
    public const int DefaultHoldMs=200,DefaultGapMs=150;
    /// <summary>From taking an intent to the first key (the banner "any key cancels").</summary>
    public const long CountdownMs=3_000;
    /// <summary>Not foreground this long while running: abort.</summary>
    public const long ForegroundAbortMs=30_000;
    /// <summary>After the terminal closes, this long of input still belongs to it (the close key's release, the hand leaving the mouse; the host sees the close
    /// up to ~350 ms late): it neither cancels a run nor shortens the countdown.</summary>
    public const long TerminalGraceMs=750;
    /// <summary>A start whose terminal stays open this long after FLY THERE is dropped ("terminal-open"): it never flies off minutes later.</summary>
    public const long TerminalWaitMs=60_000;
    /// <summary>The docking request beside the target (normal space): the time for the game's answer (granted, or denied for the distance).</summary>
    public const long NearRequestMs=12_000;
    public const int SearchRows=60,SearchPasses=2;
    /// <summary>How long one nav-panel row may take to show in Status.json Destination after it was selected.</summary>
    public const long SearchSettleMs=900;
    public const int MaximumPressFailures=3;
    /// <summary>
    /// Supercruise Assist engagement window (spec 5): the first 20 s of the travel leg after the 75 % throttle key was delivered. The client exposes NO
    /// direct "assist engaged" state: Status.json Flags/Flags2 have no such bit and the journal writes no event for it (checked against the owner's
    /// official journals 2026-11-13: SupercruiseEntry, then nothing until SupercruiseDestinationDrop/SupercruiseExit). So the window proves the assist's
    /// documented preconditions hold while it should engage - in supercruise and the game's Destination is the target - and aborts with
    /// "assist-not-engaged" (throttle zero) when one breaks. An assist that silently refuses with all of them true is caught later by the travel watchdog
    /// (<see cref="TravelCapMs"/>, "no-progress").
    /// </summary>
    public const long AssistEngageMs=20_000;
    /// <summary>A charge seen while already in supercruise (a hyperspace charge on builds without Flags2 bit 19) aborts once it lasts this long.</summary>
    public const long ChargeDebounceMs=1_500;
    /// <summary>
    /// The travel watchdog (POLICY): no arrival within 5 min + 20 ms per light second of the server's distance bound aborts with "no-progress" (throttle
    /// zero); unknown distance 45 min; at most 120 min. No signal for the distance still to go exists in Status.json or the journal in deep space, so this
    /// time bound IS the no-progress watchdog; it is generous (about twice the stock assist's time for the bound).
    /// </summary>
    public static long TravelCapMs(double? travelLs)=>travelLs is double ls&&double.IsFinite(ls)&&ls>=0?(long)Math.Min(120*60_000d,5*60_000d+ls*20):45*60_000L;
    /// <summary>The throttle-zero key after a machine-failure abort is tried this many times in all (the game in front, no player input since).</summary>
    public const int ZeroTries=3;
    /// <summary>The throttle-zero hand-back is only tried this long after the abort: a key minutes later (focus back without any input) is a stray key.</summary>
    public const long ZeroWindowMs=5_000;
    private int failures;
    private long chargingSince;
    private bool engageReported;
    // The throttle-zero hand-back after an abort: tries left and when the next may go.
    private int zeroLeft;
    private long zeroAt,zeroUntil;

    private readonly Action<string,IReadOnlyDictionary<string,string?>> log;
    private readonly Func<NavigatorBinds.Result> binds;
    public NavigatorState State { get; private set; }=NavigatorState.Disarmed;
    public string Step { get; private set; }="";
    public string Reason { get; private set; }="";
    /// <summary>The last intent seq this machine took (applied or refused).</summary>
    public long Seq { get; private set; }
    /// <summary>A Status.json Destination was seen in this session (reported to the server only: build 334925 writes it, owner run 2026-11-16).</summary>
    public bool DestinationSeen { get; private set; }
    /// <summary>The place the journal last put the ship next to (<see cref="Remember"/>); null = none known. Kept while idle too, so a start in normal
    /// space knows which place its mass lock most likely belongs to.</summary>
    public NavigatorNear? Near { get; private set; }
    public string BindsWord { get; private set; }="";
    public NavigatorIntent? Running { get; private set; }

    private List<NavigatorStep> plan=[];
    private int stepIndex,keyIndex,tries;
    private long armedAt,stepAt,confirmFrom,nextKeyAt,pausedAt,pausedTotal;
    private bool nudged,approachSeen;
    private long notFrontSince;
    // Nav-panel search (list source).
    private int searchRow,searchPass;
    private long searchCheckAt;
    private Queue<NavigatorPress> extra=new();

    public NavigatorMachine(Action<string,IReadOnlyDictionary<string,string?>> log,Func<NavigatorBinds.Result> binds){this.log=log;this.binds=binds;}

    /// <summary>The server answered schema 1 for the first time: intents up to <paramref name="baselineSeq"/> are history and never run.</summary>
    public void Consent(long baselineSeq)
    {
        if(State!=NavigatorState.Disarmed)return;
        Seq=Math.Max(0,baselineSeq);State=NavigatorState.Idle;
        Row("consent",("seq",Seq.ToString(CultureInfo.InvariantCulture)));
    }

    public bool Busy=>State is NavigatorState.Countdown or NavigatorState.Running or NavigatorState.Paused;

    public NavigatorReport Report()=>new(Seq,State.ToString().ToLowerInvariant() switch{"drydone"=>"dry-done",var s=>s},Step,Reason,BindsWord);

    public NavigatorCommand Tick(NavigatorInputs input)
    {
        if(input.Status.Destination is not null&&!DestinationSeen){DestinationSeen=true;Row("destination-seen");}
        foreach(var e in input.Events)Remember(e);
        if(State==NavigatorState.Disarmed)return NavigatorCommand.None;
        if(!Busy)
        {
            if(input.Intent is {Verb:NavigatorProtocol.Go} intent&&intent.Seq>Seq){zeroLeft=0;Take(intent,input);}
            else
            {
                if(input.Intent is {} other&&other.Seq>Seq)Seq=other.Seq;   // an abort with nothing running: nothing to stop
                if(ZeroAgain(input))return new(new NavigatorPress("SetSpeedZero"));
            }
            return NavigatorCommand.None;
        }
        foreach(var e in input.Events)Watch(e);
        if(Hazard(input) is {} hazard)return Abort(hazard,input);
        if(Charging(input) is {} charge)return Abort(charge,input);
        if(State==NavigatorState.Countdown)
        {
            // The countdown runs from FLY THERE or, when the terminal was open, from its close (+ the grace): its keys and clicks are no flight input.
            if(input.TerminalOpen)
            {
                if(Step!="wait-terminal"){Step="wait-terminal";Row("wait-terminal");}
                return input.Now-armedAt>TerminalWaitMs?Abort("terminal-open",input):NavigatorCommand.None;
            }
            if(Step!="countdown"){Step="countdown";Row("countdown-resumed",("terminal","closed"));}
            if(input.Now-HelmFrom(input)<CountdownMs)return NavigatorCommand.None;
            State=NavigatorState.Running;StartStep(0,input.Now);
        }
        notFrontSince=input.Foreground?0:notFrontSince==0?input.Now:notFrontSince;
        if(!input.Foreground||input.TerminalOpen)
        {
            if(State!=NavigatorState.Paused){State=NavigatorState.Paused;pausedAt=input.Now;Row("paused",("reason",input.Foreground?"terminal-open":"not-foreground"));}
            // Only a lost foreground ends the run: the player may watch the flight in the open terminal (the assist keeps flying; no key goes meanwhile).
            return notFrontSince!=0&&input.Now-notFrontSince>ForegroundAbortMs?Abort("not-foreground",input):NavigatorCommand.None;
        }
        if(State==NavigatorState.Paused)
        {
            var paused=input.Now-pausedAt;pausedTotal+=paused;stepAt+=paused;nextKeyAt+=paused;
            if(confirmFrom!=long.MaxValue)confirmFrom+=paused;
            if(searchCheckAt!=0)searchCheckAt+=paused;   // 0 = no row check pending
            State=NavigatorState.Running;Row("resumed",("pausedMs",paused.ToString(CultureInfo.InvariantCulture)));
        }
        return Advance(input);
    }

    /// <summary>The host pressed the key the last tick asked for (<paramref name="delivered"/> false: the foreground was lost during the hold, the key was
    /// released early: the step stays where it was and the key is pressed again when the game is back in front).</summary>
    public void Pressed(NavigatorPress press,long now,bool delivered)=>Pressed(press,now,delivered?NavigatorPressResult.Delivered:NavigatorPressResult.NotForeground);

    /// <summary>A failed press (<see cref="NavigatorPressResult.Failed"/>) is never retried blindly: the third failure in a row aborts with "keys-failed".</summary>
    public void Pressed(NavigatorPress press,long now,NavigatorPressResult result)
    {
        if(!Busy)
        {
            // The throttle-zero hand-back after an abort: logged; a press that did not arrive is tried again (ZeroAgain) while tries are left.
            if(zeroLeft>0&&press.Action=="SetSpeedZero")
            {
                Row(result==NavigatorPressResult.Delivered?"zero-pressed":"zero-not-delivered",("result",result.ToString().ToLowerInvariant()),
                    ("left",(zeroLeft-1).ToString(CultureInfo.InvariantCulture)));
                zeroLeft=result==NavigatorPressResult.Delivered?0:zeroLeft-1;zeroAt=now+500;
            }
            return;
        }
        var delivered=result==NavigatorPressResult.Delivered;
        Row(result switch{NavigatorPressResult.Delivered=>"pressed",NavigatorPressResult.NotForeground=>"press-interrupted",_=>"press-failed"},("action",press.Action),("step",Step));
        failures=result==NavigatorPressResult.Failed?failures+1:0;
        if(failures>=MaximumPressFailures&&!hazards.Contains("keys-failed"))hazards.Add("keys-failed");
        if(!delivered){nextKeyAt=now+DefaultGapMs;return;}
        if(extra.Count>0&&ReferenceEquals(extra.Peek(),press))extra.Dequeue();
        else keyIndex++;
        nextKeyAt=now+press.GapMs;
        if(extra.Count==0&&keyIndex>=Current.Keys.Count)confirmFrom=now;
    }

    // ---------------- taking an intent ----------------

    private void Take(NavigatorIntent intent,NavigatorInputs input)
    {
        Seq=intent.Seq;Running=intent;Reason="";Step="";plan=[];approachSeen=false;pausedTotal=0;failures=0;chargingSince=0;engageReported=false;notFrontSince=0;
        extra.Clear();hazards.Clear();stepEvents.Clear();
        Row("intent",("seq",intent.Seq.ToString(CultureInfo.InvariantCulture)),("action",intent.Action),("arrival",intent.Arrival),("source",intent.Source),
            ("kind",intent.Target?.Kind),("target",intent.Target?.Name),("dry",intent.Dry?"1":"0"),("ageMs",intent.AgeMs.ToString(CultureInfo.InvariantCulture)));
        if(intent.AgeMs>NavigatorProtocol.IntentMaxAgeMilliseconds){Refuse("intent-stale");return;}
        var keys=binds();BindsWord=keys.Word;
        // Only a jump action has a key: refused by its own word (the navigator never presses HyperSuperCombination: it can start a hyperspace jump).
        if(!keys.Ok){Row("binds",("problem",keys.Problem));Refuse(keys.Word==NavigatorBinds.HyperOnlyWord?NavigatorBinds.HyperOnlyWord:"binds-"+keys.Word.Replace(':','-'));return;}
        var built=Build(intent,input.Status,Near,out var refusal);
        if(built is null){Refuse(refusal!);return;}
        if(built.Count==0)
        {
            // Already there (normal space, mass-locked beside the arrive target): the helm stays with the player, no key at all.
            State=intent.Dry?NavigatorState.DryDone:NavigatorState.Arrived;Step="";Reason=NavigatorProtocol.AlreadyNear;Running=null;
            Row(intent.Dry?"dry-done":"arrived",("action",intent.Action),("reason",Reason),("target",intent.Target?.Name),("steps","0"));
            return;
        }
        plan=built;
        if(intent.Dry)
        {
            foreach(var step in plan)Row("would-press",("step",step.Id),("plan",step.Describe()));
            State=NavigatorState.DryDone;Step="";Reason="";Row("dry-done",("steps",plan.Count.ToString(CultureInfo.InvariantCulture)));
            return;
        }
        State=NavigatorState.Countdown;armedAt=input.Now;Step=input.TerminalOpen?"wait-terminal":"countdown";
        Row("countdown",("ms",CountdownMs.ToString(CultureInfo.InvariantCulture)),("steps",string.Join(",",plan.Select(s=>s.Id))),("terminal",input.TerminalOpen?"open":"closed"));
    }

    private void Refuse(string reason)
    {
        State=NavigatorState.Aborted;Reason=reason;Step="";Running=null;
        Row("refused",("reason",reason));
    }

    /// <summary>
    /// The plan for <paramref name="intent"/> from the ship's state now (spec 4.3; owner 2026-11-16: "we must be able to engage the pilot also near the
    /// station"). Null with the refusal when it cannot start; an EMPTY plan when the ship is already there (arrive, normal space, mass-locked beside the target).
    /// <para>Status.json Destination is always checked: build 334925 writes it (owner run 2026-11-16: "Destination" {System, Body 0, Name
    /// "$EXT_PANEL_ColonisationShip; Halden Horizon"} after the target was picked). A game-source start needs it to be the target; a list start selects the
    /// target in the nav panel itself until the Destination shows it (two passes, then "not-in-nav-panel"), so no manual lock is needed.</para>
    /// <para>Start states. Docked: launch, leave the mass lock, then as from normal space. Supercruise: [select], travel. Normal space, not mass-locked:
    /// [select], supercruise, travel. Normal space, mass-locked (a station, carrier or megaship is near; no journal line or Status.json field carries the
    /// distance, so the lock is the proximity signal): arrive at a dockable target the journal last put the ship beside (<paramref name="near"/>) = already
    /// there; land = [select], one docking request: granted = the docking computer lands; denied for the distance = "too-far-mass-locked" (fly closer than
    /// 7.5 km, or away until the lock clears); beside ANOTHER known place = "mass-locked" without a key.</para>
    /// </summary>
    public static List<NavigatorStep>? Build(NavigatorIntent intent,NavigatorStatus status,NavigatorNear? near,out string? refusal)
    {
        refusal=null;
        if(intent.Target is not {} target){refusal="no-target";return null;}
        if(!status.Fresh){refusal="status-stale";return null;}
        if(status.NotFlying() is {} notFlying){refusal=notFlying;return null;}
        if(status.Has(NavigatorStatus.BeingInterdicted)){refusal="interdicted";return null;}
        var land=intent.Action==NavigatorProtocol.ActionLand;
        if(land&&target.Kind is not (NavigatorProtocol.KindStation or NavigatorProtocol.KindSettlement)){refusal="not-landable";return null;}
        var matched=status.Destination is {} d&&NavigatorProtocol.SamePlace(d.Name,target.Name);
        if(intent.Source==NavigatorProtocol.SourceGame&&!matched){refusal=status.Destination is null?"no-game-target":"target-changed";return null;}
        var search=!matched;
        var docked=status.Has(NavigatorStatus.Docked);
        var cruising=status.Has(NavigatorStatus.Supercruise);
        var locked=!docked&&!cruising&&status.Has(NavigatorStatus.FsdMassLocked);
        var beside=near is {} n&&(target.MarketId!=0&&n.MarketId==target.MarketId||NavigatorProtocol.SamePlace(n.Name,target.Name));
        var elsewhere=near is not null&&!beside;
        var steps=new List<NavigatorStep>();
        if(locked)
        {
            // Mass-locked in normal space: supercruise cannot start here, and the navigator has no steering to fly out of the lock.
            if(elsewhere){refusal="mass-locked";return null;}
            if(!land)
            {
                if(beside&&target.Kind==NavigatorProtocol.KindStation)return steps;   // already there: hand back at once
                refusal="mass-locked";return null;
            }
            if(search)steps.Add(SelectStep());
            steps.Add(NearRequest());
            steps.Add(new("granted",[],"docking-granted",30_000));
            steps.Add(new("approach",[new("SetSpeedZero")],"docked",8*60_000L));
            return steps;
        }
        // Undock: the docked menu's Launch row (HYPOTHESIS: the top row; Phase 0 checklist item). A station-services screen instead = the wrong row.
        if(docked)steps.Add(new("launch",[..Repeat("UI_Up",6,120,150),new("UI_Select")],"undocked",45_000));
        // Mass lock after a launch: the ship leaves the station (auto-launch flies out with an ADC); one 50 % throttle nudge if it is still locked after 25 s
        // (safe only straight after a launch: the ship points away from the station).
        if(docked)steps.Add(new("clear",[],"mass-lock-clear",90_000,Nudge:"SetSpeed50",NudgeAfterMs:25_000));
        // The nav-panel search (list target not yet the Destination; HYPOTHESIS row macro: select opens the row's menu, select again = "select destination").
        if(search)steps.Add(SelectStep());
        // Beside a settlement in normal space without a lock (ApproachSettlement): one docking request first; denied for the distance = fly as from afar.
        if(land&&!docked&&!cruising&&beside)steps.Add(NearRequest());
        // The dedicated Supercruise action only (never HyperSuperCombination: NavigatorBinds refuses a profile without it).
        if(!cruising)steps.Add(new("cruise",[new(NavigatorBinds.SupercruiseAlias)],"supercruise",45_000));
        // Supercruise Assist engages with the target set and the throttle in the blue zone (75 %). One step, so a drop that comes within the engagement window
        // is never lost between steps: the first AssistEngageMs after the key are the engagement window, then the watchdog bound counts.
        steps.Add(new("travel",[new("SetSpeed75")],"arrival",TravelCapMs(target.TravelLs)));
        if(land)
        {
            steps.Add(new("request",RequestKeys(),"docking-requested",10_000,Tries:3,RetryMs:15_000));
            steps.Add(new("granted",[],"docking-granted",30_000));
            // Throttle zero: the Advanced Docking Computer takes over.
            steps.Add(new("approach",[new("SetSpeedZero")],"docked",8*60_000L));
        }
        else steps.Add(new("stop",[new("SetSpeedZero")],"none",0));
        return steps;
    }

    private static NavigatorStep SelectStep()=>new("select",[new("FocusLeftPanel")],"destination",SearchRows*SearchPasses*4_000L);
    /// <summary>Docking request (HYPOTHESIS macro): left panel, CONTACTS tab, the targeted station row at the top, the request button to its right.</summary>
    private static NavigatorPress[] RequestKeys()=>[new("FocusLeftPanel",GapMs:500),new("CycleNextPanel",GapMs:400),new("CycleNextPanel",GapMs:400),..Repeat("UI_Up",3,120,150),
        new("UI_Right"),new("UI_Select",GapMs:400),new("UI_Back"),new("UI_Back")];
    /// <summary>The docking request beside the target: granted = the "granted" step confirms at once and the docking computer lands; denied for the distance
    /// = too far for the 7.5 km docking range (mass-locked: refused; else the plan goes on into supercruise).</summary>
    private static NavigatorStep NearRequest()=>new("near",RequestKeys(),"docking-near",NearRequestMs);

    private static IEnumerable<NavigatorPress> Repeat(string action,int count,int hold,int gap)=>Enumerable.Range(0,count).Select(_=>new NavigatorPress(action,hold,gap));

    // ---------------- running ----------------

    private NavigatorStep Current=>plan[stepIndex];

    private void StartStep(int index,long now)
    {
        stepIndex=index;keyIndex=0;tries=1;nudged=false;stepAt=now;nextKeyAt=now;
        confirmFrom=Current.Keys.Count==0?now:long.MaxValue;
        Step=Current.Id;searchRow=0;searchPass=0;searchCheckAt=0;
        Row("step",("step",Current.Id),("plan",Current.Describe()));
    }

    private NavigatorCommand Advance(NavigatorInputs input)
    {
        var now=input.Now;
        var step=Current;
        // Keys still to press.
        if(extra.Count>0||keyIndex<step.Keys.Count)
        {
            if(now<nextKeyAt)return NavigatorCommand.None;
            return new(extra.Count>0?extra.Peek():step.Keys[keyIndex]);
        }
        if(step.Id=="select")return Search(input);
        if(step.Confirm=="docking-near")return NearAnswer(input);
        // The step's confirmation.
        switch(Confirmed(step,input))
        {
            case true:return Next(input);
            case null:return Abort(failure!,input);
        }
        var waited=now-confirmFrom;
        if(step.Nudge is {} nudge&&!nudged&&waited>=step.NudgeAfterMs)
        {
            nudged=true;extra.Enqueue(new(nudge));Row("nudge",("step",step.Id),("action",nudge));
            return NavigatorCommand.None;
        }
        // A step with tries: the keys again after RetryMs without a confirmation; the timeout counts on the last try only.
        if(step.Tries>tries&&waited>=step.RetryMs)
        {
            tries++;keyIndex=0;confirmFrom=long.MaxValue;nextKeyAt=now;
            Row("retry",("step",step.Id),("try",tries.ToString(CultureInfo.InvariantCulture)));
            return NavigatorCommand.None;
        }
        // The travel leg's bound is the no-progress watchdog (TravelCapMs).
        if(tries>=step.Tries&&waited>step.TimeoutMs)return Abort(step.Id=="travel"?"no-progress":"timeout-"+step.Id,input);
        return NavigatorCommand.None;
    }

    private string? failure;
    /// <summary>True: confirmed; false: not yet; null: failed (<see cref="failure"/>).</summary>
    private bool? Confirmed(NavigatorStep step,NavigatorInputs input)
    {
        var status=input.Status;var target=Running!.Target!;failure=null;
        bool? Fail(string reason){failure=reason;return null;}
        switch(step.Confirm)
        {
            case "none":return true;
            case "undocked":
                if(Seen("Undocked"))return true;
                // The wrong docked-menu row opened station services (GuiFocus 5) instead of launching.
                if(status.GuiFocus==5)return Fail("launch-row");
                return false;
            case "mass-lock-clear":return !status.Has(NavigatorStatus.Docked)&&!status.Has(NavigatorStatus.FsdMassLocked);
            case "supercruise":
                if(status.Has(NavigatorStatus.FsdMassLocked)&&!status.Has(NavigatorStatus.FsdCharging))return Fail("mass-locked");
                return Seen("SupercruiseEntry")||status.Has(NavigatorStatus.Supercruise);
            case "arrival":
                // The drop first: the game may clear the Destination as the ship arrives.
                foreach(var e in stepEvents)
                {
                    if(Arrived(e,target))return true;
                    if(e.Name=="SupercruiseExit")return Fail("wrong-drop");
                }
                // The engagement window (AssistEngageMs): every precondition of the assist must hold, or it cannot have engaged (no direct signal exists).
                if(input.Now-confirmFrom<=AssistEngageMs)
                {
                    if(!status.Has(NavigatorStatus.Supercruise)&&!Seen("SupercruiseEntry"))return Fail("assist-not-engaged");
                    if(status.Destination is not {} goal||!NavigatorProtocol.SameName(goal.Name,target.Name))return Fail("assist-not-engaged");
                    return false;
                }
                if(!engageReported)
                {
                    // Preconditions held for the whole window: logged as such, never as proof the assist flies.
                    engageReported=true;Row("assist-window",("result","preconditions-held"),("ms",AssistEngageMs.ToString(CultureInfo.InvariantCulture)));
                }
                if(status.Destination is {} d&&!NavigatorProtocol.SamePlace(d.Name,target.Name))return Fail("target-changed");
                if(status.Destination is null&&status.Has(NavigatorStatus.Supercruise))return Fail("target-lost");
                return false;
            case "docking-requested":
                if(WrongStation())return Fail("docking-wrong-station");
                // Only the target's answers count: the Contacts row the macro picked may be another station (then the request times out).
                if(FindAt("DockingDenied",target) is {} denied)return Fail("docking-denied-"+(denied.Reason.Length>0?denied.Reason:"unknown"));
                return SeenAt("DockingRequested",target)||SeenAt("DockingGranted",target);
            case "docking-granted":
                if(FindAt("DockingDenied",target) is {} refused)return Fail("docking-denied-"+(refused.Reason.Length>0?refused.Reason:"unknown"));
                if(SeenAt("DockingTimeout",target))return Fail("docking-timeout");
                if(SeenAt("DockingCancelled",target))return Fail("docking-cancelled");
                return SeenAt("DockingGranted",target);
            case "docked":
                if(Seen("DockingTimeout"))return Fail("docking-timeout");
                if(Seen("DockingCancelled"))return Fail("docking-cancelled");
                if(Find("Docked") is {} docked)return At(docked,target)?true:Fail("docked-elsewhere");
                return false;
            default:return Fail("unknown-confirmation");
        }
    }

    /// <summary>A journal event that ends the travel leg at <paramref name="target"/>.</summary>
    private bool Arrived(NavigatorEvent e,NavigatorTarget target)
    {
        switch(target.Kind)
        {
            case NavigatorProtocol.KindStation:
                return e.Name=="SupercruiseExit"&&NavigatorProtocol.SamePlace(e.Body,target.Name)
                    ||e.Name=="SupercruiseDestinationDrop"&&(target.MarketId!=0&&e.MarketId==target.MarketId||NavigatorProtocol.SamePlace(e.Body,target.Name));
            case NavigatorProtocol.KindSettlement:
                // Supercruise Assist glides to a settlement: ApproachSettlement (or the destination drop) first, then the exit at its planet.
                return e.Name=="SupercruiseExit"&&(approachSeen||NavigatorProtocol.SamePlace(e.Body,target.Name));
            case NavigatorProtocol.KindBody:
                return e.Name is "ApproachBody" or "SupercruiseExit"&&NavigatorProtocol.SameName(e.Body,target.Name);
            default:
                return e.Name is "SupercruiseExit" or "SupercruiseDestinationDrop"&&NavigatorProtocol.SamePlace(e.Body,target.Name);
        }
    }

    /// <summary>The nav-panel search: one row per round (select, select, wait for Destination), down one row, 60 rows, then a second pass from the top.</summary>
    private NavigatorCommand Search(NavigatorInputs input)
    {
        var target=Running!.Target!;
        if(input.Status.Destination is {} d&&NavigatorProtocol.SamePlace(d.Name,target.Name))
        {
            Row("found",("row",searchRow.ToString(CultureInfo.InvariantCulture)),("pass",searchPass.ToString(CultureInfo.InvariantCulture)));
            // Close the panel (back twice: the row menu, then the panel), then the next step.
            extra.Enqueue(new("UI_Back"));extra.Enqueue(new("UI_Back"));
            return Next(input);
        }
        if(searchCheckAt!=0&&input.Now<searchCheckAt)return NavigatorCommand.None;
        if(searchCheckAt!=0)
        {
            // This row was not the target: the next row (or the next pass).
            searchRow++;searchCheckAt=0;
            if(searchRow>=SearchRows)
            {
                searchRow=0;searchPass++;
                if(searchPass>=SearchPasses)return Abort("not-in-nav-panel",input);
                extra.Enqueue(new("UI_Back"));extra.Enqueue(new("UI_Back"));extra.Enqueue(new("FocusLeftPanel",GapMs:500));
                Row("search-pass",("pass",searchPass.ToString(CultureInfo.InvariantCulture)));
                return NavigatorCommand.None;
            }
            extra.Enqueue(new("UI_Down",120,150));
            return NavigatorCommand.None;
        }
        extra.Enqueue(new("UI_Select",GapMs:350));extra.Enqueue(new("UI_Select",GapMs:200));
        searchCheckAt=input.Now+SearchSettleMs+DefaultHoldMs*2+550;
        return NavigatorCommand.None;
    }

    /// <summary>
    /// The docking request beside the target (step "near"): granted = on to "granted" (it confirms at once, the grant is kept) and the docking computer
    /// lands; denied for the distance or no answer = too far for the 7.5 km docking range: mass-locked = refused ("too-far-mass-locked" or "timeout-near"),
    /// else on into supercruise; any other denial ends the run.
    /// </summary>
    private NavigatorCommand NearAnswer(NavigatorInputs input)
    {
        var target=Running!.Target!;
        var locked=input.Status.Has(NavigatorStatus.FsdMassLocked)&&!input.Status.Has(NavigatorStatus.Supercruise);
        if(SeenAt("DockingGranted",target))
        {
            Row("confirmed",("step","near"),("ms",(input.Now-stepAt).ToString(CultureInfo.InvariantCulture)),("answer","granted"));
            var granted=plan.FindIndex(stepIndex+1,s=>s.Id=="granted");
            StartStep(granted,input.Now);   // the step events stay: the grant confirms the "granted" step at once
            return NavigatorCommand.None;
        }
        if(WrongStation())return Abort("docking-wrong-station",input);
        var denied=FindAt("DockingDenied",target);
        var far=denied?.Reason=="distance";
        if(denied is not null&&!far)return Abort("docking-denied-"+(denied.Reason.Length>0?denied.Reason:"unknown"),input);
        if(!far&&input.Now-confirmFrom<=Current.TimeoutMs)return NavigatorCommand.None;
        Row("near-far",("answer",far?"denied-distance":"none"),("locked",locked?"1":"0"));
        if(locked)return Abort(far?"too-far-mass-locked":"timeout-near",input);
        return Next(input);
    }

    private NavigatorCommand Next(NavigatorInputs input)
    {
        Row("confirmed",("step",Current.Id),("ms",(input.Now-stepAt).ToString(CultureInfo.InvariantCulture)));
        if(stepIndex+1>=plan.Count)return Finish(input);
        StartStep(stepIndex+1,input.Now);
        // The grant can come in the same breath as the request: the docking steps keep the events of the request.
        if(Current.Id is not ("granted" or "approach"))stepEvents.Clear();
        return NavigatorCommand.None;
    }

    private NavigatorCommand Finish(NavigatorInputs input)
    {
        State=NavigatorState.Arrived;Step="";Reason=Running!.Action==NavigatorProtocol.ActionLand?"docked":"arrived";
        Row("arrived",("action",Running.Action),("arrival",Running.Arrival),("target",Running.Target?.Name),("pausedMs",pausedTotal.ToString(CultureInfo.InvariantCulture)));
        Running=null;extra.Clear();
        return NavigatorCommand.None;
    }

    // ---------------- hazards and aborts ----------------

    private readonly List<NavigatorEvent> stepEvents=[];
    private readonly List<string> hazards=[];
    private bool Seen(string name)=>stepEvents.Any(e=>e.Name==name);
    private NavigatorEvent? Find(string name)=>stepEvents.FirstOrDefault(e=>e.Name==name);
    /// <summary>A docking event of the target (its market id, else its name; a carrier's events name the callsign alone).</summary>
    /// <summary>A docking event of the target: its market id or its name (a hub's market id can move band, 3760001024 then 3850001024 in the owner's
    /// journals of 2026-11-16; a carrier's events name the callsign alone). Another station still has another name.</summary>
    private static bool At(NavigatorEvent e,NavigatorTarget target)=>target.MarketId!=0&&e.MarketId==target.MarketId||NavigatorProtocol.SamePlace(e.Station,target.Name);
    /// <summary>A docking request or grant that went to another place (the Contacts row the macro picked was not the target).</summary>
    private bool WrongStation()=>stepEvents.Any(e=>e.Name is "DockingRequested" or "DockingGranted"&&(e.Station.Length>0||e.MarketId!=0)&&!At(e,Running!.Target!));
    private bool SeenAt(string name,NavigatorTarget target)=>stepEvents.Any(e=>e.Name==name&&At(e,target));
    private NavigatorEvent? FindAt(string name,NavigatorTarget target)=>stepEvents.FirstOrDefault(e=>e.Name==name&&At(e,target));

    /// <summary>
    /// The place the journal last put the ship next to (<see cref="Near"/>): Undocked, Docked and the docking answers name it (a denial for the distance
    /// too: the player asked it from nearby), a supercruise drop at a station or with a market id, ApproachSettlement; Location docked or at a station. Cleared
    /// by SupercruiseEntry, a jump, Location elsewhere, LoadGame, Died and Shutdown.
    /// </summary>
    private void Remember(NavigatorEvent e)
    {
        switch(e.Name)
        {
            case "Undocked" or "Docked" or "DockingRequested" or "DockingGranted" or "DockingDenied" or "DockingTimeout" or "DockingCancelled" when e.Station.Length>0||e.MarketId!=0:
                Near=new(e.Station,e.MarketId);break;
            case "SupercruiseExit" when e.BodyType=="Station":Near=new(e.Body,0);break;
            case "SupercruiseExit":Near=null;break;
            case "SupercruiseDestinationDrop" when e.MarketId!=0:Near=new(e.Body,e.MarketId);break;
            case "ApproachSettlement":Near=new(e.Station,e.MarketId);break;
            case "Location" when e.Reason=="docked"&&(e.Station.Length>0||e.MarketId!=0):Near=new(e.Station,e.MarketId);break;
            case "Location" when e.BodyType=="Station":Near=new(e.Body,0);break;
            case "Location" or "SupercruiseEntry" or "FSDJump" or "LoadGame" or "Died" or "Shutdown":Near=null;break;
            case "StartJump" when e.Reason=="hyperspace":Near=null;break;
        }
    }

    private void Watch(NavigatorEvent e)
    {
        // During the countdown no step listens, but a hazard (attack, interdiction, death, a jump) still ends the run before its first key.
        if(State!=NavigatorState.Countdown)stepEvents.Add(e);
        if(Running?.Target is {Kind:NavigatorProtocol.KindSettlement} target&&(e.Name is "ApproachSettlement" or "SupercruiseDestinationDrop")
            &&(target.MarketId!=0&&e.MarketId==target.MarketId||NavigatorProtocol.SameName(e.Name=="ApproachSettlement"?e.Station:e.Body,target.Name)))approachSeen=true;
        switch(e.Name)
        {
            case "Interdicted" or "EscapeInterdiction":hazards.Add("interdicted");break;
            case "UnderAttack" when e.Reason=="you":hazards.Add("attacked");break;
            case "HullDamage" when e.Reason=="you":hazards.Add("attacked");break;
            case "Died":hazards.Add("died");break;
            case "LoadGame" or "Shutdown":hazards.Add("game-left");break;
            // StartJump also announces a supercruise entry (JumpType Supercruise): only a hyperspace jump leaves the system.
            case "StartJump" when e.Reason=="hyperspace":hazards.Add("jumped");break;
            case "FSDJump":hazards.Add("jumped");break;
        }
    }

    private string? Hazard(NavigatorInputs input)
    {
        // Player input first: a STOP click is itself input, and the player who touched anything gets the helm with no key at all. A newer intent in the
        // same tick is consumed too: a start that came with the input never runs after it.
        if(PlayerTookHelm(input))
        {
            if(input.Intent is {} newer&&newer.Seq>Seq){Seq=newer.Seq;Row("ignored",("seq",newer.Seq.ToString(CultureInfo.InvariantCulture)),("reason","player-input"));}
            return "player-input";
        }
        if(input.Intent is {} intent&&intent.Seq>Seq)
        {
            Seq=intent.Seq;
            if(intent.Verb==NavigatorProtocol.Abort)return "stopped";
            Row("ignored",("seq",intent.Seq.ToString(CultureInfo.InvariantCulture)),("reason","busy"));
        }
        if(hazards.Count>0){var first=hazards[0];hazards.Clear();return first;}
        if(input.Now-input.LastPollOkAt>NavigatorProtocol.DeadManMilliseconds)return "server-lost";
        if(!input.Status.Fresh)return "status-stale";
        // Docked is the goal of a landing, so it is no hazard; landed on a planet surface is (no auto-launch from the ground here).
        // A settlement pad may report Landed beside Docked in the tick the landing completes: not a hazard while the docking computer lands.
        if(input.Status.NotFlying() is {} notFlying&&!(notFlying=="landed"&&Step=="approach"))return notFlying;
        if(input.Status.Has(NavigatorStatus.BeingInterdicted))return "interdicted";
        return null;
    }

    /// <summary>
    /// An FSD charge the plan never asked for: a hyperspace charge (Flags2 bit 19) at any step, or any charge outside the "cruise" step (in supercruise, on
    /// builds without bit 19, after <see cref="ChargeDebounceMs"/> so the tick that ends the supercruise charge is not taken for a new one). The navigator
    /// never presses a jump key; a charge means another key, a macro or the player started one. The helm goes back with the throttle at zero; the charge
    /// itself is the player's to cancel (the jump key again).
    /// </summary>
    private string? Charging(NavigatorInputs input)
    {
        var status=input.Status;
        if((status.Flags2&NavigatorStatus.FsdHyperdriveCharging)!=0)return "hyperdrive-charging";
        if(State!=NavigatorState.Running||Step=="cruise"||!status.Has(NavigatorStatus.FsdCharging)){chargingSince=0;return null;}
        if(chargingSince==0)chargingSince=input.Now;
        return input.Now-chargingSince>=ChargeDebounceMs?"fsd-charging":null;
    }

    /// <summary>Machine failures (no player involved) end with the throttle at zero; a player input, an attack, an interdiction or a lost foreground never
    /// get a key (the player has the helm at once).</summary>
    public static bool ZeroOnAbort(string reason)=>reason.StartsWith("timeout-",StringComparison.Ordinal)&&reason!="timeout-near"||reason.StartsWith("docking-",StringComparison.Ordinal)
        ||reason is "wrong-drop" or "launch-row" or "server-lost" or "not-in-nav-panel" or "mass-locked" or "target-lost" or "stopped"
            or "assist-not-engaged" or "no-progress" or "hyperdrive-charging" or "fsd-charging";
    // "keys-failed" gets no key either: the keys are what failed.

    /// <summary>Player input after this host time takes the helm: the run's arming, or the terminal's close plus <see cref="TerminalGraceMs"/> (never while
    /// the terminal is open: ReShade gives the game none of that input).</summary>
    private long HelmFrom(NavigatorInputs input)=>input.TerminalOpen?long.MaxValue:Math.Max(armedAt,input.TerminalClosedAt==0?0:input.TerminalClosedAt+TerminalGraceMs);
    /// <summary>The player took the helm since the run armed: a keyboard or mouse input after <see cref="HelmFrom"/>, or any stick movement (never masked).</summary>
    private bool PlayerTookHelm(NavigatorInputs input)=>input.LastPlayerInputAt>HelmFrom(input)||input.LastStickInputAt>armedAt;

    private NavigatorCommand Abort(string reason,NavigatorInputs input)
    {
        var step=Step;
        State=NavigatorState.Aborted;Reason=reason;
        Row("aborted",("reason",reason),("step",step),("target",Running?.Target?.Name));
        Running=null;extra.Clear();hazards.Clear();stepEvents.Clear();Step=step;
        // A throttle-zero key after a machine failure (tried up to ZeroTries times), only while the game is in front, the ship is flying (not docked) and
        // the player has not touched anything since the run armed (whatever the reason: the player who touched the controls has the helm).
        zeroLeft=ZeroOnAbort(reason)&&!PlayerTookHelm(input)?ZeroTries:0;zeroAt=0;zeroUntil=input.Now+ZeroWindowMs;
        return ZeroAgain(input)?new(new NavigatorPress("SetSpeedZero")):NavigatorCommand.None;
    }

    /// <summary>One more throttle-zero try is due: tries left, its time, the game in front, flying and not docked, no player input since the run armed.</summary>
    private bool ZeroAgain(NavigatorInputs input)
    {
        if(zeroLeft<=0)return false;
        // A STOP from the open terminal: the key waits for its close (it would drive the terminal), and the window counts from then.
        // An expired window never revives (a terminal opened minutes after the abort gets no stray key).
        if(input.Now>zeroUntil||PlayerTookHelm(input)){zeroLeft=0;return false;}
        if(input.TerminalOpen){zeroUntil=input.Now+ZeroWindowMs;return false;}
        if(input.Now<zeroAt||!input.Foreground||!input.Status.Fresh||input.Status.NotFlying() is not null||input.Status.Has(NavigatorStatus.Docked))return false;
        zeroAt=long.MaxValue;   // until Pressed reports this try
        return true;
    }

    /// <summary>The host's game process ended or the executor stops: whatever ran is aborted (no key).</summary>
    public void Stop(string reason)
    {
        if(Busy){State=NavigatorState.Aborted;Reason=reason;Running=null;Row("aborted",("reason",reason),("step",Step));}
    }

    private void Row(string name,params (string Key,string? Value)[] fields)
    {
        var map=new Dictionary<string,string?>(StringComparer.Ordinal);
        foreach(var (key,value) in fields)map[key]=value;
        try{log(name,map);}catch{}
    }
}
