using System.Globalization;
using System.Text;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// In-game chat command line (testing_tools/living-world/backend/CHAT-COMMANDS.md).
/// <para>EVIDENCE (capture full-20261031-044401, 02:15:08Z and 02:21:14Z): a line typed in chat is sent as POST user/textchatlog twice, query
/// textTime (seconds, fractional; the two posts of one line differ by under 1 ms: 13437886611.284252 / .284712), type=sent, toUser, fromUser,
/// fTime (equal), with the typed text as the raw UTF-8 request body (9 bytes "hi pilots", not form-encoded); the official reply is 204, empty.
/// The route's validation and the 204 stay in <see cref="NativeAuxiliaryServices"/>.</para>
/// <para>POLICY (our mod): a validated type=sent line whose trimmed text starts with "/" (or "!", in case the client keeps a slash line to
/// itself: UNKNOWN) is a local command, matched case-insensitively and never forwarded or stored as chat. The answer is a server-authored inbox
/// mail (shown even without the push channel; the client polls the inbox every 300 s), plus a newInboxMessage push after the commit when the
/// push channel is live (INFERENCE: the name is a registered push type, payload members unknown: an empty object). The client's double post
/// runs a command once: the same text with a textTime within <see cref="DedupeSeconds"/> of a remembered one (or, without a textTime, within
/// the same window of server time) is a repeat.</para>
/// <para>Calls are serialized by the data authority (OfflineGameData.calls), so the in-memory state needs no lock. Runs inside the dispatch
/// transaction: refusals (NativeDataException) are answered by mail and change nothing; any other fault propagates and nothing is written
/// (the command is then not remembered: it is staged in Handle and remembered by Flush after the commit).</para>
/// </summary>
internal sealed partial class NativeChatCommands(NativeCarrierManagement carriers,Func<long> clock,Func<ulong,string?> systemName)
{
    internal const double DedupeSeconds=2;
    internal const int Remembered=16,MaximumCommandChars=256;
    internal const string Sender="EDO",InboxPush="newInboxMessage";
    internal static readonly string HelpText=string.Join("\n",
        "Commands (type them in chat; \"!\" works instead of \"/\"):",
        "/help - this list",
        "/power - Powerplay cargo, quota and available care packages",
        "/race [1-201] - weekly Powerplay standings near you or a given place",
        "/carrier come - summon your fleet carrier to you with a normal jump, about 15 minutes (also /carrier summon, /fc come)",
        "/carrier support - combat support (server option): your carrier makes a normal jump to 5-7 km from your position reported 3 minutes before it leaves; it costs tritium and has a long cooldown, and an unsafe spot is refused",
        "/carrier status - your carrier's system, body, state, departure, tritium and balance",
        "/carrier route <system> - plot a multi-jump route for your carrier (the closest names are listed when it is ambiguous)",
        "/carrier route go - start the plotted route now; /carrier route at <YYYY-MM-DD HH:MM> - start it (or move its start) at that UTC time",
        "  (add confirm, e.g. /carrier route go confirm, to start a route whose tritium does not cover the way back)",
        "/carrier route - the route's state; /carrier route pause|resume|cancel - control it (jumps run on their own, also while you are away)",
        "/carrier wallet [today|7d|30d|60d] - your carrier's income and expense by category (default 7 days)",
        "/carrier order <commodity> <tonnes> <premium%> - quote a delivery order for your carrier (needs a running bar or Secure Warehouse); /carrier order go places it",
        "/carrier orders - your delivery orders; /carrier order cancel <id>; /carrier order premium <id> <pct> (while still searching)",
        "/carriers - NPC shuttle carriers here and the next arrivals (also /carriers <system>)",
        "/route <callsign or name> - an NPC shuttle carrier's next stops",
        "/account - your open civil claims (misfires never make you Wanted)",
        "/pay <claim id> [lawyer] - pay one claim (no fee docked, +5% in space; lawyer: x1.25 + 10,000, no transfer fee; paid at your next docking, nav beacon scan or Save and Exit)",
        "/pay all - pay every open claim; /pay cancel - drop the queued payments",
        "/dispute <claim id> - dispute one claim once (the claimant government's rule decides)",
        "/summons - your court summons: where to appear, the deadline and the ways to pay",
        "/pay summons|bail|lawyer [summons id] - pay a summons by chat (damages, 25% bail, or the lawyer: x1.25 + 10,000)",
        "/justice convert - turn old misfire bounties (from before the misfire rule) into claims, once",
        "/squadron - your squadron, its bank, its carrier and a queued bank transfer",
        "/squadron create TAG1 Name | leave TAG1 | restore - local membership, reload after changes",
        "/squadron deposit <amount> - move your credits into the squadron bank (e.g. 25b, 500m, 1,000,000)",
        "/squadron withdraw <amount> - move squadron bank credits back to you",
        "/squadron cancel - drop the queued transfer",
        "/economy near [state] [ly] - live economy states around you (e.g. /economy near outbreak 50); /economy system [name] - one system's states and shortages",
        "  (a bank transfer is applied when you next Save and Exit to the main menu)");
    /// <summary>Commands of committed dispatches (the dedupe memory); <see cref="staged"/> joins it in <see cref="Flush"/>, so a command whose
    /// dispatch failed (nothing written) is not remembered and its second post runs it.</summary>
    private readonly List<(string Text,double? TextTime,long At)> recent=[];
    private (string Text,double? TextTime,long At)? staged;
    private readonly List<(string Name,string Payload)> pending=[];
    /// <summary>Test seam: every push attempted by <see cref="Flush"/> (name, payload, delivered), bounded.</summary>
    internal List<(string Name,string Payload,bool Delivered)> History{get;}=[];

    /// <summary>First words of the known commands. POLICY: a "!" line is a command only when it starts with one of them, so ordinary chat
    /// ("!!!", "!lol") never answers with an "Unknown command" mail; a "/" line is always a command (unknown ones get the help list).</summary>
    internal static readonly string[] Known=["power","race","help","?","commands","carrier","fc","carriers","route","account","squadron","pay","dispute","justice","summons","economy","events","director","engineering","guard","autopilot","missions","intervene"];
    /// <summary>Commander interventions (EDO_INTERVENTION, NativeInterventions); null: "/intervene" says they are not available.</summary>
    internal NativeInterventions? Interventions{get;set;}
    /// <summary>The event-director commands (docs/EVENT-DIRECTOR-SPEC.md 4.8); null: "/events" and "/director" say they are not available.</summary>
    internal NativeDirectorCommands? Director{get;set;}
    /// <summary>The engineering chat commands (docs/CUSTOM-ENGINEERING.md section 10); null: "/engineering" says they are not available.</summary>
    internal NativeEngineeringServices? Engineering{get;set;}
    private string Help()=>(Director is null?HelpText:HelpText+"\n"+NativeDirectorCommands.Help)+(Interventions is null?"":"\n"+NativeInterventions.Help(false));
    /// <summary>The live-economy commands (docs/ECONOMY-LIVE.md section 8); null: "/economy" says they are not available.</summary>
    internal NativeEconomyCommands? Economy{get;set;}
    /// <summary>"/missions context": the mission context index's view of the docked station (docs/MISSION-LOGIC-SPEC.md slice 0); null: not available.</summary>
    internal MissionContextCommands? Missions{get;set;}
    /// <summary>The colonisation test aid "/colony fill" (docs/COLONISATION-PLAYABLE-SPEC.md section 10.1); answered only while the opt-in is on, so the off behaviour stays identical.</summary>
    internal NativeColonisationServices? Colonisation{get;set;}
    /// <summary>The guard probe's TEST-server toggle (NativeGuardProbeServices; off or null: "/guard" says it is not available).</summary>
    internal NativeGuardProbeServices? Guard{get;set;}
    /// <summary>The autopilot probe's TEST-server toggle (NativeAutopilotProbeServices; off or null: "/autopilot" says it is not available).</summary>
    internal NativeAutopilotProbeServices? Autopilot{get;set;}
    /// <summary>Faction wars are on (EDO_FACTION_WARS): "/news name off|on" sets the commander's opt-out from named war news. False: "/news" is an unknown command, as before.</summary>
    internal bool FactionWarNews{get;set;}
    internal const string NewsSubject="War news";
    /// <summary>The NPC shuttle carriers (NativeNpcCarriers; null or not loaded: the schedule commands say so).</summary>
    internal NativeNpcCarriers? Npc{get;init;}
    /// <summary>The command words of a chat line (lower-case invariant), or null when the line is not a command.</summary>
    internal static string[]? Parse(string text)
    {
        text=text.Trim();
        if(text.Length is <2 or >MaximumCommandChars||text[0] is not('/' or '!'))return null;
        var words=text[1..].Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
        if(words.Length==0||words.Any(word=>word.Any(char.IsControl)))return null;
        words=words.Select(word=>word.ToLowerInvariant()).ToArray();
        return text[0]=='!'&&!Known.Contains(words[0])?null:words;
    }

    /// <summary>
    /// A validated user/textchatlog POST (the caller replies 204 whatever happens here). Returns true when a command ran, so the caller
    /// re-observes the owned carrier (stale systems, push plan).
    /// </summary>
    internal bool Handle(AccountState account,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(query.GetValueOrDefault("type")!="sent")return false;
        string text;
        try{text=new UTF8Encoding(false,true).GetString(body);}
        catch(DecoderFallbackException){return false;}
        if(Parse(text) is not {} words)return false;
        // With the director off, "!events" and "!director" stay ordinary chat, as before (a "/" line answers with the unknown-command mail, the default below).
        if(Director is null&&text.TrimStart().StartsWith('!')&&words[0] is "events" or "director")return false;
        var now=clock();var line=string.Join(' ',words);
        double? time=double.TryParse(query.GetValueOrDefault("textTime"),NumberStyles.Float,CultureInfo.InvariantCulture,out var parsed)&&double.IsFinite(parsed)?parsed:null;
        recent.RemoveAll(entry=>now-entry.At>60);
        if(recent.Any(entry=>entry.Text==line&&(time is {} t&&entry.TextTime is {} seen?Math.Abs(t-seen)<=DedupeSeconds:now-entry.At<=DedupeSeconds)))
        {
            Log("debug","chat.command.repeat","Repeated chat command ignored (the client posts every line twice).",line,null);
            return false;
        }
        staged=(line,time,now);
        // The dedupe key is case-insensitive. Preserve the commander's spelling in the display name.
        if(words is ["squadron","create",_,_,..])
        {
            var original=text.Trim()[1..].Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
            Array.Copy(original,3,words,3,words.Length-3);
        }
        var (subject,reply,outcome)=Run(account,words,now);
        Log("info","chat.command","Chat command answered by inbox mail.",line,outcome);
        Mail(account,subject,reply,now);
        return true;
    }

    /// <summary>After the dispatch committed: remembers the command (dedupe) and sends the pushes it queued (live push channel only; never throws).</summary>
    internal void Flush(OfflinePushHub? hub)
    {
        if(staged is {} done){recent.Add(done);staged=null;if(recent.Count>Remembered)recent.RemoveAt(0);}
        Guard?.Commit();
        Autopilot?.Commit();
        if(pending.Count==0)return;
        var queued=pending.ToArray();pending.Clear();
        if(hub is null)return;
        foreach(var (name,payload) in queued)
        {
            bool delivered;
            try{delivered=hub.Push(name,payload);}
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                OfflineDiagnostics.Current?.Write("error","chat","chat.push.failed","Chat command push could not be sent.",new Dictionary<string,string?>{["push"]=name},error);
                delivered=false;
            }
            if(History.Count<256)History.Add((name,payload,delivered));
        }
    }
    /// <summary>Drops what a failed dispatch staged and queued (called before every data call).</summary>
    internal void Discard(){pending.Clear();staged=null;Guard?.Discard();Autopilot?.Discard();}

    private (string Subject,string Body,string Outcome) Run(AccountState account,string[] words,long now)
    {
        switch(words)
        {
            case ["power"]:return PowerStatus(account,now);
            case ["race",..]:return RacePage(account,words,now);
            case ["help" or "?" or "commands",..]:return ("EDO commands",Help(),"help");
            case ["carrier" or "fc"] or ["carrier" or "fc","help",..]:return ("EDO commands",Help(),"help");
            case ["carrier" or "fc","come" or "summon",..]:return Summon(account,now);
            case ["carrier" or "fc","support",..]:return Support(account,now);
            case ["carrier" or "fc","status",..]:return Status(account,now);
            case ["carrier" or "fc","rescue"]:return BlindRescue(account,now);
            case ["carrier" or "fc","route",..]:return CarrierRoute(account,words[2..],now);
            case ["carrier" or "fc","wallet" or "finance",..]:return Wallet(account,words[2..],now);
            case ["carrier" or "fc","orders"]:return CarrierOrders(account,now);
            case ["carrier" or "fc","order" or "orders",..]:return CarrierOrder(account,words[2..],now);
            case ["carriers",..]:return Schedule(account,words[1..],now);
            case ["route",..]:return Route(words[1..],now);
            // FRONTIER-JUSTICE-DESIGN.md slices 1-2: the open claims of the justice ledger (NativeJustice.AccountText), after the deadline rules.
            case ["account",..]:NativeJustice.Sweep(account,now);return ("Your account",NativeJustice.AccountText(account),"account");
            // Slice 2 (design 3.5, 3.6, 9.2): the same code paths as the terminal's claim actions (NativeJusticeActions), in this dispatch's transaction.
            case ["pay","cancel",..]:return CancelPayments(account);
            // Slice 4: the summons payments (NativeJusticeActions.QueueSummons); with one open summons the id may be left out.
            case ["summons",..]:NativeJustice.Sweep(account,now);return ("Your summons",NativeJusticeSummons.AccountLines(account) is {Length:>0} lines?lines:"You have no court summons.","summons");
            case ["pay","summons" or "bail" or "lawyer"]:return PaySummons(account,words[1],null,now);
            case ["pay","summons" or "bail" or "lawyer",var summonsId]:return PaySummons(account,words[1],summonsId,now);
            case ["pay","all",..]:return PayClaims(account,null,now);
            case ["pay",var id]:return PayClaims(account,id,now);
            case ["pay",var id,NativeJusticeActions.Damages]:return PayClaims(account,id,now);
            case ["pay",var id,NativeJusticeActions.Lawyer]:return PayClaims(account,id,now,NativeJusticeActions.Lawyer);
            case ["dispute",var id]:return DisputeClaim(account,id,now);
            case ["justice","convert"]:return ConvertBounties(account,now);
            case ["pay",..] or ["dispute",..] or ["justice",..]:
                return ("Claims","Usage: /pay <claim id>, /pay all, /pay cancel, /pay summons|bail|lawyer [summons id], /dispute <claim id>, /justice convert. Claim ids are listed by /account.","usage");
            case ["squadron","create" or "restore" or "leave" or "disband",..]:return Membership(account,words[1..],now);
            case ["squadron",..]:return Squadron(account,words[1..]);
            case ["engineering",..]:return Engineering?.Command(account,words[1..])??(NativeEngineeringServices.CommandSubject,"The engineering commands are not available on this server.","off");
            // TEST server only (EDO_COLONISATION_TESTAID=1, NativeColonisationServices.TestAid): without it the commands refuse and change nothing.
            case ["colony","fill"] when Colonisation is {Enabled:true} services:return ("Colonisation",services.FillHub(account)??"",services.TestAid?"done":"off");
            case ["colony","expire"] when Colonisation is {Enabled:true} services:return ("Colonisation",services.ExpireHub(account)??"",services.TestAid?"done":"off");
            case ["colony","stock"] when Colonisation is {Enabled:true} services:return ("Colonisation",services.StockCarrier(account)??"",services.TestAid?"done":"off");
            // Guard probe (TEST server only, spec 2026-11-12-edo-guard-probe-design.md): the intent is published after the commit (Flush).
            case ["guard",..]:return Guard?.Command(words[1..],NativeGameLanguage.Russian(account))
                ??(NativeGuardProbeServices.Subject,NativeGuardProbeServices.NotAvailable(NativeGameLanguage.Russian(account)),"off");
            // Autopilot probe (TEST server only, EDO-autopilot-scratch/REPORT.md): fly is published after the commit, stop at once.
            case ["autopilot",..]:return Autopilot?.Command(words[1..],NativeGameLanguage.Russian(account))
                ??(NativeAutopilotProbeServices.Subject,NativeAutopilotProbeServices.NotAvailable(NativeGameLanguage.Russian(account)),"off");
            case ["economy",..]:return Economy?.Run(account,words[1..],now)??(NativeEconomyCommands.Subject,"The live economy commands are not available on this server.","off");
            case ["missions",..]:return Missions?.Run(account,words[1..],now)??(MissionContextCommands.Subject,"The mission context commands are not available on this server.","off");
            case ["intervene",..]:return Interventions?.Command(account,words[1..],now)??(NativeInterventions.Subject,"Faction interventions are not available on this server.","off");
            // Faction wars (EDO_FACTION_WARS, TEST only; owner FW-D40): a commander's own opt-out from being named in war news. Off: "/news" stays unknown, as before.
            case ["news","name",var choice] when FactionWarNews&&choice is "off" or "on":
                account.NativePreferences.FactionWarNewsOptOut=choice=="off";
                return (NewsSubject,choice=="off"?"War news will never name you. Stories already published stay as they are. /news name on allows it again."
                    :"War news may name you when you decide a war (rarely; a shadow identity shows its ship instead). /news name off refuses it.","news-name-"+choice);
            case ["news",..] when FactionWarNews:
                return (NewsSubject,"Usage: /news name off - never be named in war news; /news name on - allow it again. Now: "+(account.NativePreferences.FactionWarNewsOptOut?"off":"on")+".","usage");
            case ["events",..] when Director is not null:return Director.Events(account,words[1..],now);
            case ["director",..] when Director is not null:return Director.Director(account,words[1..],now);
            default:
                // Parse refused control characters, which would make the mail invalid (NativeInboxMessage.Validate).
                var shown=string.Join(' ',words);
                // The echo is cut at 64 UTF-16 units, never inside a surrogate pair (a lone surrogate would make the mail unserializable).
                if(shown.Length>64)shown=shown[..(char.IsHighSurrogate(shown[63])?63:64)];
                return ("Unknown command","Unknown command: /"+shown+"\n\n"+HelpText,"unknown");
        }
    }

    // ---------------- frontier justice slice 2 (FRONTIER-JUSTICE-DESIGN.md 3.5, 3.6, 9.2) ----------------
    internal const string PaymentSubject="Claim payment";
    private const string PaymentNote="It is paid at your next docking or nav beacon scan (or at the main menu after Save and Exit), when the game takes the new "
        +"balance at once; never mid-flight (the game would refuse every purchase until it reloads your commander). /pay cancel drops it.";
    private static NativeClaim? Claim(AccountState account,string id)=>ulong.TryParse(id.TrimStart('#'),NumberStyles.None,CultureInfo.InvariantCulture,out var claimId)
        ?account.NativeJustice?.Claims.FirstOrDefault(claim=>claim.Id==claimId):null;
    private static string Refusal(JusticeActionException error)=>error.Message+(error.Details?.GetValueOrDefault("shortfall") is >0 and var shortfall
        ?" ("+NativeJustice.Credits(shortfall)+" short; available "+NativeJustice.Credits(error.Details!["have"])+")":"");
    /// <summary>/pay &lt;id&gt; and /pay all: queues the payments (NativeJusticeActions.Queue); <see cref="SettleClaims"/> moves the credits at the main menu.</summary>
    private static (string,string,string) PayClaims(AccountState account,string? id,long now,string mode=NativeJusticeActions.Damages)
    {
        NativeJustice.Sweep(account,now);
        var ledger=NativeJusticeActions.Ledger(account);
        List<NativeClaim> claims;
        if(id is null)claims=ledger.Claims.Where(claim=>NativeJusticeActions.Owed(claim)>0&&!NativeJustice.Queued(ledger,claim.Id)).OrderBy(claim=>claim.Id).ToList();
        else if(Claim(account,id) is {} claim)claims=[claim];
        else return (PaymentSubject,"No claim #"+Clip(id.TrimStart('#'))+". Type /account for your open claims.","unknown-claim");
        try
        {
            var queued=NativeJusticeActions.Queue(account,claims,mode,now);
            var lines=queued.Items.Select(item=>"#"+item.Claim.Id.ToString(CultureInfo.InvariantCulture)+" "+item.Claim.ClaimantName+": "+NativeJustice.Credits(item.Quote.Owed)
                +(item.Quote.Fee>0?" + "+NativeJustice.Credits(item.Quote.Fee)+(mode==NativeJusticeActions.Lawyer?" lawyer premium":" transfer fee (in space)"):""));
            return (PaymentSubject,string.Join("\n",(queued.Items.Count==1?"Payment queued:":queued.Items.Count+" payments queued:"),string.Join("\n",lines),
                "Total: "+NativeJustice.Credits(queued.Total)+".",PaymentNote),"queued");
        }
        catch(JusticeActionException error){return (PaymentSubject,"Not queued: "+Refusal(error)+".","refused");}
    }
    /// <summary>
    /// /pay summons|bail|lawyer [id] (slice 4): damages on an active summons queue its claims like /pay (5 % in space); on a refused one /pay summons
    /// queues the refusal payment (the debt plus 50 %); bail and the lawyer are summons payments (NativeJusticeActions.QueueSummons).
    /// </summary>
    private static (string,string,string) PaySummons(AccountState account,string mode,string? id,long now)
    {
        NativeJustice.Sweep(account,now);
        var ledger=NativeJusticeActions.Ledger(account);
        var open=ledger.Summonses.Where(value=>value.Status is NativeJusticeSummons.Active or NativeJusticeSummons.Refused).ToList();
        NativeSummons? summons;
        if(id is null)
        {
            if(open.Count!=1)return (PaymentSubject,open.Count==0?"You have no open court summons.":"You have "+open.Count+" summonses: name one, e.g. /pay "+mode+" "
                +open[0].Id.ToString(CultureInfo.InvariantCulture)+". /summons lists them.","usage");
            summons=open[0];
        }
        else if(!ulong.TryParse(id.TrimStart('#'),NumberStyles.None,CultureInfo.InvariantCulture,out var number)||(summons=open.FirstOrDefault(value=>value.Id==number)) is null)
            return (PaymentSubject,"No open summons "+Clip(id.TrimStart('#'))+". /summons lists them.","unknown-summons");
        var resolved=mode switch{"bail"=>NativeJusticeActions.Bail,"lawyer"=>NativeJusticeActions.Lawyer,
            _=>summons.Status==NativeJusticeSummons.Refused?NativeJusticeActions.Refusal:NativeJusticeActions.Damages};
        try
        {
            var queued=resolved==NativeJusticeActions.Damages
                ?NativeJusticeActions.Queue(account,NativeJusticeSummons.Claims(ledger,summons),NativeJusticeActions.Damages,now)
                :NativeJusticeActions.QueueSummons(account,summons,resolved,now);
            var what=resolved switch{NativeJusticeActions.Bail=>"Bail",NativeJusticeActions.Lawyer=>"The lawyer",NativeJusticeActions.Refusal=>"Clearing the refused summons",_=>"Damages"};
            return (PaymentSubject,what+" for the summons of "+summons.ClaimantName+" is queued: "+NativeJustice.Credits(queued.Total)
                +(resolved==NativeJusticeActions.Bail?". The summons ends; the rest is due again in 10 h of play.":".")+"\n"+PaymentNote,"queued");
        }
        catch(JusticeActionException error){return (PaymentSubject,"Not queued: "+Refusal(error)+".","refused");}
    }
    private static (string,string,string) CancelPayments(AccountState account)
    {
        var dropped=NativeJusticeActions.Cancel(account);
        return (PaymentSubject,dropped==0?"No payment was queued.":dropped==1?"The queued payment is dropped.":dropped+" queued payments are dropped.","cancel");
    }
    private static (string,string,string) DisputeClaim(AccountState account,string id,long now)
    {
        const string Subject="Claim dispute";
        NativeJustice.Sweep(account,now);
        if(Claim(account,id) is not {} claim)return (Subject,"No claim #"+Clip(id.TrimStart('#'))+". Type /account for your open claims.","unknown-claim");
        try
        {
            var rule=NativeJusticeActions.ApplyDispute(account,claim,NativeNotoriety.Played(account),now);
            return (Subject,"Claim #"+claim.Id.ToString(CultureInfo.InvariantCulture)+" ("+claim.ClaimantName+") disputed. "+rule.Rule+"\n"
                +NativeJustice.Credits(rule.Before)+" -> "+NativeJustice.Credits(rule.After)+(rule.Waived?" (waived).":"."),"disputed");
        }
        catch(JusticeActionException error){return (Subject,"Dispute rejected for claim #"+claim.Id.ToString(CultureInfo.InvariantCulture)+": "+error.Message+".","refused");}
    }
    private static (string,string,string) ConvertBounties(AccountState account,long now)
    {
        const string Subject="Bounty conversion";
        try
        {
            var done=NativeJusticeActions.Convert(account,now);
            if(done.Converted==0)return (Subject,"No old misfire bounty was found (a converted row has no murder, no fine and a value of at most "
                +NativeJustice.Credits(NativeJusticePolicy.ConvertMaximumValue)+"). Nothing changed; /justice convert stays available.","none");
            var text=done.Converted+(done.Converted==1?" bounty row":" bounty rows")+" ("+NativeJustice.Credits(done.Total)+") became misfire claims of "
                +NativeJustice.Credits(NativeJusticePolicy.ConvertClaim)+" each:\n"
                +string.Join("\n",done.Claims.Select(claim=>"#"+claim.Id.ToString(CultureInfo.InvariantCulture)+" "+claim.ClaimantName));
            if(done.Kept>0)text+="\n"+done.Kept+" more stayed game bounties: the claims list is full.";
            if(done.HandinCleared)text+="\nYour pending surrender is cleared.";
            text+="\nThe game may still show you Wanted until you relog (Save and Exit, then Continue).";
            return (Subject,text,"converted");
        }
        catch(JusticeActionException error){return (Subject,"Not converted: "+error.Message+".","refused");}
    }

    /// <summary>
    /// The queued claim payments (NativeJusticeActions.Settle), run by the data authority at a dispatch made while no game session is selected (main
    /// menu, launch), beside <see cref="SettleSquadronBank"/>; answered by mail, then the deadline rules run. Inside the dispatch transaction. Never
    /// throws: a fault drops the queue (logged), nothing moves. Returns true when payments were queued.
    /// </summary>
    internal bool SettleClaims(AccountState account)
    {
        var now=clock();
        NativeJusticeActions.Settlement? result;
        var (save,ledger,rows)=(account.NativeSave,account.NativeJustice is {} current?NativeJustice.Clone(current):null,account.WalletScratch?.Pending.Count??0);
        try{result=NativeJusticeActions.Settle(account,now);}
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            // Nothing moves: a fault part way must not keep the debit with the claims still open.
            account.NativeSave=save;account.NativeJustice=ledger!;
            account.WalletScratch?.Pending.RemoveRange(rows,account.WalletScratch.Pending.Count-rows);
            account.NativeJustice?.PendingPayments.Clear();
            OfflineDiagnostics.Current?.Write("error","chat","justice.payment.failed","Queued claim payments failed; they are dropped.",exception:error);
            return true;
        }
        try{NativeJustice.Sweep(account,now);}
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("error","chat","justice.sweep.failed","The claim deadline rules failed.",exception:error);}
        if(result is null)return false;
        var lines=new List<string>();
        lines.AddRange(result.Paid.Select(item=>"Paid: #"+item.Claim.Id.ToString(CultureInfo.InvariantCulture)+" "+item.Claim.ClaimantName+", "+NativeJustice.Credits(item.Charged)+"."));
        lines.AddRange(result.Skipped.Select(item=>"Not paid: #"+item.ClaimId.ToString(CultureInfo.InvariantCulture)+" ("+item.Reason+"). Queue it again if you still want to pay."));
        if(result.Paid.Count>0)lines.Add("Charged: "+NativeJustice.Credits(result.Charged)+". Your credits: "+NativeJustice.Credits(result.Balance)+".");
        Mail(account,PaymentSubject,string.Join("\n",lines),now);
        return true;
    }

    internal const string FinePaymentSubject="Fine and bounty payment";
    /// <summary>
    /// The game fines and bounties queued from the terminal (NativeFinePayments.Settle, Interstellar Factors rules), run beside <see cref="SettleClaims"/>
    /// at a dispatch made while no game session is selected; answered by mail. Inside the dispatch transaction. Never throws: a fault drops the queue
    /// (logged) and restores what the settlement touched (credits, rows, surrender, the identity's rows, wallet rows). Returns true when payments were queued.
    /// </summary>
    internal bool SettleFines(AccountState account)
    {
        var now=clock();
        if(account.NativeJustice is not {PendingFines.Count:>0} current)return false;
        // An identity past its lifetime ends first (as at crime/pay), before the snapshot: a rollback never brings back an ended identity.
        try{NativeShadowBroker.Sweep(account,now);}
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","chat","justice.fine.sweep.failed","The shadow identity sweep failed before the fine payments.",exception:error);}
        current=account.NativeJustice;
        var identity=account.NativeShadowBroker?.Identity;
        var (save,ledger,bounties,handin,debts,rows)=(account.NativeSave,NativeJustice.Clone(current),account.NativeCombat.Bounties,account.NativeCombat.Handin,identity?.Debts,
            account.WalletScratch?.Pending.Count??0);
        NativeFinePayments.Settlement? result;
        try{result=NativeFinePayments.Settle(account,now);}
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            account.NativeSave=save;account.NativeJustice=ledger;account.NativeCombat.Bounties=bounties;account.NativeCombat.Handin=handin;
            if(identity is not null&&debts is not null)identity.Debts=debts;
            account.WalletScratch?.Pending.RemoveRange(rows,account.WalletScratch.Pending.Count-rows);
            account.NativeJustice.PendingFines.Clear();
            OfflineDiagnostics.Current?.Write("error","chat","justice.fine.payment.failed","Queued fine payments failed; they are dropped.",exception:error);
            return true;
        }
        if(result is null)return false;
        static string Name(ulong id,string name)=>name.Length>0?name:"faction "+id.ToString(CultureInfo.InvariantCulture);
        var lines=new List<string>();
        lines.AddRange(result.Paid.Select(item=>"Paid: "+Name(item.Row.FactionId,item.Row.FactionName)+", "+NativeJustice.Credits(item.Charged)
            +" ("+NativeJustice.Credits(item.Row.Value)+" + 25% Interstellar Factors)."));
        lines.AddRange(result.Skipped.Select(item=>"Not paid: "+Name(item.FactionId,item.Name)+" ("+item.Reason+"). Pay it again in the terminal if you still want to."));
        if(result.Paid.Count>0)lines.Add("Charged: "+NativeJustice.Credits(result.Charged)+". Your credits: "+NativeJustice.Credits(result.Balance)+".");
        Mail(account,FinePaymentSubject,string.Join("\n",lines),now);
        return true;
    }

    /// <summary><c>/carrier rescue</c>: back to the position before the last blind jump the owner rode (NativeCarrierManagement.BlindRescue).</summary>
    private (string,string,string) BlindRescue(AccountState account,long now)
    {
        const string Subject="Carrier rescue";
        var outcome=carriers.BlindRescue(account,now);
        if(!outcome.Done)return (Subject,"Rescue refused: "+outcome.Message,outcome.Code);
        // No server push moves a running client: the game shows the new place after a relog only.
        return (Subject,"Moved back to "+Name(outcome.System)+", in your ship in open space where the blind jump left. The game shows it only after a relog: "
            +"go to the main menu now and continue.","rescued");
    }

    private (string,string,string) Summon(AccountState account,long now)
    {
        const string Subject="Carrier summon";
        var outcome=carriers.Summon(account);
        if(outcome.Kind=="refused")return (Subject,CallRefused("Summon refused: ",account,outcome),"refused");
        // New texts follow the game's language (refusal reasons stay the server's English).
        using var language=TerminalLanguage.Scope(NativeGameLanguage.Of(account));
        var carrier=account.NativeFleetCarrier!.Carrier!;var label=Label(carrier);
        var here=account.NativeSave!.Profile.CurrentSystem;
        if(outcome.Route is {} route)return (Subject,RouteReply(account,carrier,outcome,route,now,support:false),outcome.Kind);
        switch(outcome.Kind)
        {
            case "aboard":return (Subject,"You are aboard "+label+" already.","aboard");
            case "in-place":return (Subject,label+" is already there in "+Name(here)+" ("+(outcome.Where??NativeCarrierManagement.NextToYou)+"; nothing changed).","in-place");
            case "en-route":
            {
                var jump=carrier.Jump!;
                return (Subject,TerminalLanguage.Tr("{0} уже летит в {1}: {2}.","{0} is already on its way to {1}: {2}.",label,Name(jump.SystemAddress),
                    NativeCarrierManagement.Departs(jump.DepartureUnix,now)),"en-route");
            }
            default:
            {
                var jump=carrier.Jump!;
                // EVIDENCE-backed pushes need the commander in the carrier's system; the owner panel follows from carrierUpdated (INFERENCE: the
                // callback re-reads the owner document, NativeCarrierPushPublisher), queued here because the carrier has not moved yet.
                // POLICY: the jump is already scheduled here; a fault building the push payload only skips the push (the mail still follows).
                QueueScheduledJump(account,carrier,now);
                return (Subject,string.Join("\n",ScheduledLines(carrier,jump,label,now,support:false,outcome)),"scheduled");
            }
        }
    }

    /// <summary>The reply lines of a scheduled call jump (<c>/carrier come</c>, <c>/carrier support</c>), in the game's language: the jump (between systems or within
    /// one), "departs in mm:ss", the arrival rule (the pose is settled from the latest position at the pad lockdown), the tritium, and the hidden-jump note.</summary>
    private List<string> ScheduledLines(NativeOwnedCarrier carrier,NativeCarrierJump jump,string label,long now,bool support,NativeCarrierManagement.SummonOutcome outcome)
    {
        var within=jump.SystemAddress==carrier.SystemAddress;
        var lines=new List<string>
        {
            within
                ?TerminalLanguage.Tr("{0} прыгнет к вам внутри {1}{2}: {3}; прыжок около {4} с.","{0} will jump to you within {1}{2}: {3}; the jump takes about {4} s.",
                    label,Name(jump.SystemAddress),support?TerminalLanguage.Tr(" как поддержка"," as support"):"",NativeCarrierManagement.Departs(jump.DepartureUnix,now),NativeCarrierManagement.JumpSeconds)
                :TerminalLanguage.Tr("{0} прыгнет из {1} в {2} ({3} св. лет){4}: {5}; прыжок около {6} с.","{0} will jump from {1} to {2} ({3} ly){4}: {5}; the jump takes about {6} s.",
                    label,Name(carrier.SystemAddress),Name(jump.SystemAddress),jump.Distance.ToString("0.##",CultureInfo.InvariantCulture),
                    support?TerminalLanguage.Tr(" как поддержка"," as support"):"",NativeCarrierManagement.Departs(jump.DepartureUnix,now),NativeCarrierManagement.JumpSeconds),
            ArrivalNote(support,outcome),
            TerminalLanguage.Tr("Тритий: {0} т из {1} т.","Tritium: {0} t of {1} t.",jump.Fuel,carrier.Fuel)
                +(support?" "+TerminalLanguage.Tr("Следующий вызов поддержки через {0} мин.","Next support call in {0} min.",Minutes(carrier.SupportCooldownUntil-now)):""),
        };
        if(jump.Hidden)lines.Add(HiddenNote());
        if(support)lines.Add(NativeCarrierManagement.SupportNotChecked);
        return lines;
    }

    /// <summary>Where a call jump arrives (CARRIER-SUPPORT.md 5), in the game's language.</summary>
    internal static string ArrivalNote(bool support,NativeCarrierManagement.SummonOutcome? outcome=null)
    {
        // Owner request 2026-11-16: docked at (or flying near) the colonisation hub, the call arrives next to the hub.
        if(outcome?.Pose==NativeCarrierManagement.ColonyHubKind)return HubArrivalNote(outcome.Where);
        if(support)
            return TerminalLanguage.Tr("За 3 минуты до вылета, если вы летите в той системе, точка прибытия переносится в 5-7 км от вашей последней позиции; иначе остаётся рядом с местом вызова или на обычной стоянке.",
                "3 minutes before departure, if you are flying in that system, the arrival point moves to 5-7 km from your latest reported position; otherwise it stays next to where you called from, or at its normal parking place.");
        var lead=outcome?.Pose switch
        {
            "commander"=>TerminalLanguage.Tr("Прибудет рядом с вами.","It arrives next to you."),
            "commander-moved"=>TerminalLanguage.Tr("Прибудет недалеко от вас ({0}).","It arrives near you ({0}).",outcome.Where??""),
            // The server's own English place text (as the jump's Arrive): the beacon ring, a body of the system.
            _ when outcome?.Where is {Length:>0} where&&where!=NativeCarrierManagement.NextToYou
                =>TerminalLanguage.Tr("Где он прибудет: {0}.","Where it arrives: {0}.",where),
            _=>TerminalLanguage.Tr("Прибудет на обычную стоянку системы.","It arrives at the system's usual parking place."),
        };
        return lead+" "+TerminalLanguage.Tr("За 3 минуты до вылета, если вы летите в той системе, точка прибытия переносится в 15-30 км от вашей последней позиции.",
            "3 minutes before departure, if you are flying in that system, the arrival point moves to 15-30 km from your latest reported position.");
    }
    /// <summary>Where a call next to a colonisation hub arrives (<paramref name="where"/>: <see cref="NativeCarrierManagement.NextToColonyShip"/> or
    /// <see cref="NativeCarrierManagement.NextToColonyDepot"/>), in the current text language.</summary>
    internal static string HubArrivalNote(string? where)
    {
        var (min,max)=((int)(NativeCarrierManagement.HubOffsetMin/1000),(int)(NativeCarrierManagement.HubOffsetMax/1000));
        var lead=where==NativeCarrierManagement.NextToColonyDepot
            ?TerminalLanguage.Tr("Прибудет рядом со строительной площадкой колонии, в {0}-{1} км от неё.","It arrives next to the colony construction site, {0}-{1} km from it.",min,max)
            :where==NativeCarrierManagement.NextToColonyPort
            ?TerminalLanguage.Tr("Прибудет рядом с портом колонии, в {0}-{1} км от него.","It arrives next to the colony port, {0}-{1} km from it.",min,max)
            :TerminalLanguage.Tr("Прибудет рядом с кораблём колонизации, в {0}-{1} км от него.","It arrives next to the colonisation ship, {0}-{1} km from it.",min,max);
        return lead+" "+TerminalLanguage.Tr("За 3 минуты до вылета точку проверят снова: если вы ещё в доке там или летите в пределах {0} км от него, она останется там.",
            "3 minutes before departure the point is checked again: still docked there or flying within {0} km of it, it stays there.",(int)(NativeCarrierManagement.HubNearDistance/1000));
    }
    /// <summary>The note of a hidden call jump (<see cref="NativeCarrierJump.Hidden"/>).</summary>
    internal static string HiddenNote()
        =>TerminalLanguage.Tr("Игра не покажет отсчёт и прыжок (online.carrierSupport.sameSystemJump выключен): носитель переместится, когда отсчёт закончится.",
            "The game will not show a countdown or a jump for this move (online.carrierSupport.sameSystemJump is off): the carrier moves when the countdown ends.");

    /// <summary>"/carrier support" (CARRIER-SUPPORT.md): the reply mail of <see cref="NativeCarrierManagement.Support"/>.</summary>
    private (string,string,string) Support(AccountState account,long now)
    {
        const string Subject="Carrier support";
        var outcome=carriers.Support(account);
        if(outcome.Kind=="refused")return (Subject,CallRefused("Support refused: ",account,outcome),"refused");
        using var language=TerminalLanguage.Scope(NativeGameLanguage.Of(account));
        var carrier=account.NativeFleetCarrier!.Carrier!;var label=Label(carrier);
        var here=account.NativeSave!.Profile.CurrentSystem;
        if(outcome.Route is {} route)return (Subject,RouteReply(account,carrier,outcome,route,now,support:true),outcome.Kind);
        switch(outcome.Kind)
        {
            case "aboard":return (Subject,"You are aboard "+label+" already.","aboard");
            case "in-place":return (Subject,label+" is already next to you in "+Name(here)+" ("+outcome.Where+"; nothing changed, nothing charged).","in-place");
            case "en-route":
            {
                var jump=carrier.Jump!;
                // A plain jump already under way (past its departure) cannot become a support jump: it arrives at its own pose.
                if(!jump.Support)
                    return (Subject,TerminalLanguage.Tr("{0} уже летит в {1}; делать его поддержкой поздно, он прибудет на запланированное место: {2}.",
                        "{0} is already on its way to {1}; it is too late to make it a support jump, it arrives at its scheduled place: {2}.",
                        label,Name(jump.SystemAddress),NativeCarrierManagement.Departs(jump.DepartureUnix,now)),"en-route");
                return (Subject,TerminalLanguage.Tr("{0} уже летит в {1} как поддержка: {2}.","{0} is already on its way to {1} as support: {2}.",
                    label,Name(jump.SystemAddress),NativeCarrierManagement.Departs(jump.DepartureUnix,now))+"\n"+ArrivalNote(support:true)
                    +"\n"+TerminalLanguage.Tr("Тритий при прыжке: {0} т из {1} т.","Tritium at the jump: {0} t of {1} t.",jump.Fuel,carrier.Fuel),"en-route");
            }
            default:
            {
                var jump=carrier.Jump!;
                QueueScheduledJump(account,carrier,now);
                return (Subject,string.Join("\n",ScheduledLines(carrier,jump,label,now,support:true,outcome)),"scheduled");
            }
        }
    }
    private static long Minutes(long seconds)=>Math.Max(1,(seconds+59)/60);

    /// <summary>
    /// The refusal of a call (owner rules 2026-11-13): short of Tritium with the numbers and the next step, no route with the planner's reason, both in the game's
    /// language; every other refusal keeps <paramref name="prefix"/> and the server's English reason.
    /// </summary>
    private static string CallRefused(string prefix,AccountState account,NativeCarrierManagement.SummonOutcome outcome)
    {
        using var language=TerminalLanguage.Scope(NativeGameLanguage.Of(account));
        return outcome.Code switch
        {
            "fuel" when outcome.Needed is {} needed&&outcome.Available is {} available=>NativeCarrierManagement.ShortText(needed,available,outcome.Hops),
            "no-route"=>NativeCarrierManagement.NoRouteText(outcome.Detail),
            "route-loading"=>NativeCarrierManagement.NoRouteText("catalog_loading"),
            _=>prefix+outcome.Reason,
        };
    }

    /// <summary>The reply of a call that started a route (the commander more than 500 ly away) or found one under way, in the game's language; a started route
    /// queues the first hop's carrierUpdated patch like any scheduled call.</summary>
    private string RouteReply(AccountState account,NativeOwnedCarrier carrier,NativeCarrierManagement.SummonOutcome outcome,NativeCarrierManagement.CallRouteInfo route,long now,bool support)
    {
        var started=outcome.Kind=="route";
        if(started&&carrier.Jump is not null)QueueScheduledJump(account,carrier,now);
        var lines=NativeCarrierManagement.RouteLines(route,started,support,now);
        if(support&&started)
        {
            lines.Add(TerminalLanguage.Tr("Следующий вызов поддержки через {0} мин.","Next support call in {0} min.",Minutes(carrier.SupportCooldownUntil-now)));
            lines.Add(NativeCarrierManagement.SupportNotChecked);
        }
        return string.Join("\n",lines);
    }
    /// <summary>The carrierUpdated patch of a jump scheduled by this command, sent by <see cref="Flush"/> after the commit.</summary>
    private void QueueScheduledJump(AccountState account,NativeOwnedCarrier carrier,long now)
    {
        if(NativeCarrierPushPublisher.ScheduledJumpPatch(account,carrier,now) is {} push)pending.Add(push);
    }

    /// <summary>"/carriers [system]": the schedule query (NativeNpcCarriers.DescribeSystem) for the commander's system or a named route stop.</summary>
    private (string,string,string) Schedule(AccountState account,string[] rest,long now)
    {
        const string Subject="NPC carriers";
        if(Npc?.Fleet is not {} fleet)return (Subject,"NPC carrier routes are not loaded (launcher opt-in EDO_NPC_CARRIERS).","off");
        ulong system;
        if(rest.Length==0)system=account.NativeSave?.Profile.CurrentSystem??0;
        else if(fleet.FindSystem(string.Join(' ',rest)) is {} found)system=found;
        else return (Subject,"No NPC carrier route stops at \""+Clip(string.Join(' ',rest))+"\".","unknown-system");
        return (Subject,Npc.DescribeSystem(system,now,NpcName),"schedule");
    }

    /// <summary>"/route &lt;callsign or name&gt;": an NPC carrier's position and next stops (NativeNpcCarriers.DescribeCarrier).</summary>
    private (string,string,string) Route(string[] rest,long now)
    {
        const string Subject="NPC carrier route";
        if(Npc?.Fleet is not {} fleet)return (Subject,"NPC carrier routes are not loaded (launcher opt-in EDO_NPC_CARRIERS).","off");
        if(rest.Length==0)return (Subject,"Usage: /route <callsign or name>, e.g. /route "+fleet.Carriers[0].Carrier.Callsign,"usage");
        if(fleet.Find(string.Join(' ',rest)) is not {} carrier)return (Subject,"No NPC carrier is called \""+Clip(string.Join(' ',rest))+"\".","unknown-carrier");
        return (Subject,Npc.DescribeCarrier(carrier,now,NpcName),"route");
    }
    private string NpcName(ulong system)=>Npc?.Fleet?.StopName(system) is {Length:>0} stop?stop:Name(system);
    internal const string SquadronSubject="Squadron bank";
    private const string SettleNote="It is applied when you next Save and Exit to the main menu: your balance cannot change while you fly (the game would refuse "
        +"every purchase until it reloads your commander). Then Continue.";

    /// <summary>"/squadron [status|deposit N|withdraw N|cancel]": the local squadron bank (NativeSquadronBank; POLICY, CARRIER-VENDOR.md "Squadron carrier").</summary>
    private static (string,string,string) Squadron(AccountState account,string[] rest)
    {
        if(account.NativeProfile?.Squadron is not {} squadron||NativeSquadronBank.Balance(account) is not {} bank)
            return (SquadronSubject,"You are not in a squadron. Use /squadron create TAG1 Name to found a local squadron."
                +(account.NativeProfile?.ParkedSquadron is null?"":" Use /squadron restore to return to your imported squadron."),"none");
        switch(rest)
        {
            case [] or ["status",..] or ["bank",..]:
            {
                var carrier=account.NativeFleetCarrier?.SquadronCarrier is {} owned&&owned.SquadronId==squadron.Id
                    ?(owned.VanityName.Length>0?owned.VanityName+" ("+owned.Callsign+")":"Fleet Carrier "+owned.Callsign):"none";
                var credits=account.NativeSave is null?0:NativeStationModel.Current(account).Snapshot.Credits;
                return (SquadronSubject,string.Join("\n",
                    "Squadron: "+squadron.Name+" ["+squadron.Tag+"]",
                    "/squadron leave "+squadron.Tag+(squadron.LocalFounder?" dissolves this local squadron.":" parks this membership for /squadron restore."),
                    "Bank: "+NativeSquadronBank.Text(bank),
                    "Your credits: "+NativeSquadronBank.Text(credits),
                    "Queued transfer: "+Queued(squadron.PendingBankTransfer),
                    "Squadron carrier: "+carrier,
                    "A squadron carrier costs "+NativeSquadronBank.Text(NativeCarrierVendor.Offers[1].Price)+", paid from the bank."),"status");
            }
            case [var verb,var text] when verb is "deposit" or "withdraw":
            {
                if(NativeSquadronBank.ParseAmount(text) is not {} amount)return (SquadronSubject,"Usage: /squadron "+verb+" <amount>, e.g. 25b, 500m or 1,000,000.","usage");
                try
                {
                    var total=NativeSquadronBank.Queue(account,verb=="deposit"?amount:-amount);
                    return (SquadronSubject,string.Join("\n",(verb=="deposit"?"Deposit":"Withdrawal")+" of "+NativeSquadronBank.Text(amount)+" queued.",
                        "Queued in all: "+Queued(total)+".",SettleNote,"Bank now: "+NativeSquadronBank.Text(bank)+". /squadron cancel drops it."),verb);
                }
                catch(InvalidDataException error){return (SquadronSubject,(verb=="deposit"?"Deposit":"Withdrawal")+" refused: "+error.Message,"refused");}
            }
            case ["cancel",..]:
            {
                var dropped=NativeSquadronBank.Cancel(account);
                return (SquadronSubject,dropped==0?"No bank transfer was queued.":"Queued transfer dropped: "+Queued(dropped)+".","cancel");
            }
            default:
                return (SquadronSubject,"Usage: /squadron, /squadron deposit <amount>, /squadron withdraw <amount>, /squadron cancel.","usage");
        }
        static string Queued(long signed)=>signed==0?"none":signed>0?NativeSquadronBank.Text(signed)+" into the bank":NativeSquadronBank.Text(-signed)+" out of the bank";
    }

    /// <summary>
    /// The queued squadron bank transfer (NativeSquadronBank.ApplyPending), run by the data authority at a dispatch made while no game session is
    /// selected (main menu, launch); answered by mail. Inside the dispatch transaction (commits with the call). Returns true when a transfer was
    /// queued (applied or refused).
    /// </summary>
    internal bool SettleSquadronBank(AccountState account)
    {
        (bool Applied,long Amount,long Credits,long Bank,string? Reason)? applied;
        // POLICY: never fails the data call (it runs before every main-menu call: a fault here would block the menu and the login). ApplyPending
        // dropped the queue before anything could throw, so a faulting transfer is dropped (logged), never retried, and nothing moved.
        try{applied=NativeSquadronBank.ApplyPending(account);}
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            if(account.NativeProfile?.Squadron is {} squadron)squadron.PendingBankTransfer=0;
            OfflineDiagnostics.Current?.Write("error","chat","squadron.bank.transfer.failed","Queued squadron bank transfer failed; it is dropped.",exception:error);
            return true;
        }
        if(applied is not {} result)return false;
        var amount=NativeSquadronBank.Text(Math.Abs(result.Amount))+(result.Amount>0?" into the squadron bank":" out of the squadron bank");
        Mail(account,SquadronSubject,result.Applied
            ?"Transfer done: "+amount+".\nBank: "+NativeSquadronBank.Text(result.Bank)+"\nYour credits: "+NativeSquadronBank.Text(result.Credits)
            :"Transfer not done ("+result.Reason+"): "+amount+". Nothing moved; queue it again if you still want it.",clock());
        return true;
    }

    private static string Clip(string text){text=new string(text.Where(c=>!char.IsControl(c)).ToArray());return text.Length>40?text[..(char.IsHighSurrogate(text[39])?39:40)]:text;}

    private (string,string,string) Status(AccountState account,long now)
    {
        const string Subject="Carrier status";
        // The personal carrier, else the squadron carrier.
        if((account.NativeFleetCarrier?.Carrier??account.NativeFleetCarrier?.SquadronCarrier) is not {} carrier)return (Subject,"You do not own a fleet carrier.","none");
        var body=carrier.BodyAddress>>55 is var index&&carrier.BodyAddress!=0?"body "+index.ToString(CultureInfo.InvariantCulture):"none (system frame)";
        string state,departure="none";
        if(carrier.Jump is {} jump)
        {
            state=now>=jump.DepartureUnix?"jumping to "+Name(jump.SystemAddress)
                :"jump to "+Name(jump.SystemAddress)+" scheduled ("+NativeCarrierManagement.DepartureState(jump.DepartureUnix,now)+")";
            departure=When(jump.DepartureUnix,now);
        }
        else state=now<carrier.CooldownUntil?"parked, jump drive cooling down ("+(carrier.CooldownUntil-now)+" s left)":"parked";
        var here=account.NativeSave?.Profile.CurrentSystem==carrier.SystemAddress?" (your system)":"";
        return (Subject,string.Join("\n",
            Label(carrier),
            "System: "+Name(carrier.SystemAddress)+here,
            "Body: "+body,
            "State: "+state,
            "Departure: "+departure,
            "Tritium: "+carrier.Fuel+" / "+carrier.FuelCapacity+" t",
            "Balance: "+Credits(carrier.Balance)+" (available "+Credits(NativeCarrierManagement.Available(carrier))+")"),"status");
    }

    /// <summary>
    /// "/carrier wallet [today|7d|30d|60d]" (CARRIER-WALLET.md): the carrier wallet's period summary by category (NativeCarrierWalletReader, the
    /// terminal's read), the personal carrier, else the squadron carrier. English like every chat reply; read-only.
    /// </summary>
    private (string,string,string) Wallet(AccountState account,string[] rest,long now)
    {
        const string Subject="Carrier wallet";
        if((account.NativeFleetCarrier?.Carrier??account.NativeFleetCarrier?.SquadronCarrier) is not {} carrier)return (Subject,"You do not own a fleet carrier.","none");
        var period=rest.Length==0?"7d":rest[0];
        if(NativeCarrierWalletReader.Days(period) is not {} days)return (Subject,"Usage: /carrier wallet [today|7d|30d|60d] (default 7d).","usage");
        var view=NativeCarrierWalletReader.Read(carrier,now,period,limit:1);
        static string Signed(long value)=>(value>0?"+":"")+Credits(value);
        var lines=new List<string>
        {
            Label(carrier)+" - wallet, "+(days==1?"today":"last "+days+" days")+" (UTC, from "+NativeCarrierWalletReader.Iso(view.From)[..10]+")",
            "Income: "+Signed(view.Summary.Income),
            "Expense: "+Signed(view.Summary.Expense),
            "Net: "+Signed(view.Summary.Net),
        };
        if(view.Summary.Transfers!=0)lines.Add("Owner transfers: "+Signed(view.Summary.Transfers));
        lines.Add("Balance: "+Credits(view.Summary.Balance)+" (available "+Credits(view.Summary.Available)+"; reserved for upkeep "+Credits(view.Summary.Reserved.Upkeep)
            +", for orders "+Credits(view.Summary.Reserved.Orders)+")");
        var active=view.ByCategory.Where(total=>total.Income!=0||total.Expense!=0).ToArray();
        if(active.Length==0)lines.Add("No carrier transactions in this period.");
        else
        {
            lines.Add("By category:");
            foreach(var total in active)
                lines.Add("  "+NativeCarrierWallet.Of(total.Code).English+": "+string.Join(" / ",new[]{total.Income!=0?Signed(total.Income):null,total.Expense!=0?Signed(total.Expense):null}.OfType<string>()));
        }
        if(view.LifetimeSince is {} since)
        {
            var income=view.Lifetime.Where(total=>total.Kind=="income").Sum(total=>total.Income+total.Expense);
            var expense=view.Lifetime.Where(total=>total.Kind=="expense").Sum(total=>total.Income+total.Expense);
            lines.Add("Since "+NativeCarrierWalletReader.Iso(since)[..10]+": income "+Signed(income)+", expense "+Signed(expense)+".");
        }
        lines.Add("Rows are kept "+NativeCarrierWallet.RetentionDays+" days; the full list is in the EDO terminal.");
        return (Subject,string.Join("\n",lines),"wallet");
    }

    /// <summary>The server-authored reply mail (from <see cref="Sender"/>, unread, no embargo), committed with the call; queues newInboxMessage.</summary>
    internal void Mail(AccountState account,string subject,string body,long now)
    {
        if(ServerMail(account,subject,body,now))pending.Add((InboxPush,"{}"));
    }

    /// <summary>
    /// Stores a server-authored mail (from <see cref="Sender"/>, unread, no embargo) in the commander's save, inside the caller's transaction.
    /// POLICY: it replaces an older unread EDO mail with the same subject, so repeated commands and route events never pile up and evict unread
    /// mail. Returns false (logged, nothing changed) without a save or when the save cannot hold it; never throws for that.
    /// </summary>
    internal static bool ServerMail(AccountState account,string subject,string body,long now)
    {
        if(account.NativeSave is null)return false;
        try
        {
            var save=NativeStationModel.Current(account);
            var inbox=save.Inbox.Where(old=>!(old.From==Sender&&!old.Read&&old.Subject==subject)).ToArray();
            var mail=NativeInboxMessage.Create(inbox,Math.Max(0,now),0,subject,body) with{From=Sender};
            NativeStationModel.Commit(account,save with{Inbox=NativeInboxMessage.Prepend(inbox,mail)});
            return true;
        }
        catch(Exception error)when(error is NativeDataException or ArgumentException or InvalidOperationException or InvalidDataException or OverflowException)
        {
            // POLICY: the chat line is still acknowledged 204 (a route event still happens); a mail the save cannot hold is only logged.
            OfflineDiagnostics.Current?.Write("warning","chat","chat.reply.failed","Server mail could not be stored.",
                new Dictionary<string,string?>{["subject"]=subject},error);
            return false;
        }
    }

    private string Name(ulong system)
    {
        string? name=null;
        try{name=systemName(system);}
        // POLICY: a name is cosmetic; any lookup fault falls back to the address and never fails the chat line.
        catch(Exception error)when(error is not OutOfMemoryException){}
        return string.IsNullOrWhiteSpace(name)?"system "+system.ToString(CultureInfo.InvariantCulture):name;
    }
    private static string Label(NativeOwnedCarrier carrier)=>carrier.VanityName.Length>0?carrier.VanityName+" ("+carrier.Callsign+")":"Fleet Carrier "+carrier.Callsign;
    private static string Credits(long value)=>value.ToString("#,0",CultureInfo.InvariantCulture)+" CR";
    private static string When(long unix,long now)
    {
        var left=unix-now;
        var relative=left>0?"in "+(left/60>0?left/60+" min ":"")+left%60+" s":"started "+(-left)+" s ago";
        return DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime.ToString("HH:mm:ss",CultureInfo.InvariantCulture)+" UTC ("+relative+")";
    }
    private static void Log(string level,string name,string message,string line,string? outcome)
        =>OfflineDiagnostics.Current?.Write(level,"chat",name,message,new Dictionary<string,string?>{["command"]=line.Length>64?line[..64]:line,["outcome"]=outcome});
}
