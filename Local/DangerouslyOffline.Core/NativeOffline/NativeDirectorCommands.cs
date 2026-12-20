using System.Globalization;
using System.Text;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The event director's chat commands (docs/EVENT-DIRECTOR-SPEC.md 4.8; answered by inbox mail like every chat command, plain English):
/// <list type="bullet">
/// <item><c>/events [ly]</c>: running events around the commander and rumours shown as rumours (needs <c>news</c>).</item>
/// <item><c>/director preview [ly] [days]</c>: the only command that may look ahead (Administrator, <c>devCommands</c>).</item>
/// <item><c>/director status</c>, <c>/director spawn &lt;kind&gt; [tier] [shape]</c>, <c>/director end &lt;id&gt;</c>, <c>/director twist &lt;id&gt; [outcome]</c>: developer tools.</item>
/// </list>
/// Station and goods are named only for systems whose shard is already loaded (a chat command must not stall the data authority on a 13-36 MB shard).
/// </summary>
internal sealed class NativeDirectorCommands(NativeDirector director,Func<ulong,string?> name,Func<ulong,SystemEconomy?> peek,EconomyReference reference)
{
    internal const string Subject="Event director";
    internal const int MaximumListed=12;
    internal const double DefaultLy=50,MaximumLy=200;
    private const double MaximumPreviewDays=30,DefaultPreviewDays=2;

    internal static string Help=>string.Join("\n",
        "/events [ly] - running events around you (default 50 ly, at most 200)",
        "/director preview [ly] [days] - upcoming events (administrators, online.director.devCommands)");
    /// <summary>The system a command is about: the commander's current one.</summary>
    private static ulong Here(AccountState account)=>account.NativeSave?.Profile.CurrentSystem??0;

    internal (string Subject,string Body,string Outcome) Events(AccountState account,string[] words,long now)=>Events(Here(account),words,now);
    internal (string Subject,string Body,string Outcome) Events(ulong here,string[] words,long now)
    {
        if(!director.Settings.News)return (Subject,"The event news is off on this server (server.json online.director.news).","off");
        var ly=DefaultLy;
        if(words.Length>0)
        {
            if(!TryLy(words[0],out ly))return (Subject,"Usage: /events [ly]","usage");
        }
        if(director.Point(here) is not {} point)return (Subject,"Your position is not known to the event index yet; try again in a minute.","no-position");
        var running=director.Running(point,ly,now);
        var rumours=director.Candidates(point,ly,Math.DivRem(now,3600).Quotient-1,Math.DivRem(now,3600).Quotient+director.Options.RumourLeadHoursMax+1)
            .Where(entry=>entry.Event.RumourLeadHours>0&&now>=entry.Event.Onset-entry.Event.RumourLeadHours*3600L&&now<entry.Event.Onset).ToArray();
        var text=new StringBuilder("Events within ").Append(F(ly)).Append(" ly of ").Append(name(here)??"you").Append(": ")
            .Append(running.Count).Append(" running").Append(rumours.Length>0?", "+rumours.Length+" rumoured":"").Append(".\n");
        foreach(var (item,distance) in running.Take(MaximumListed))text.Append("- ").Append(Row(item,distance,now)).Append('\n');
        if(running.Count>MaximumListed)text.Append("  and ").Append(running.Count-MaximumListed).Append(" more.\n");
        foreach(var (item,distance) in rumours.Take(4))
            text.Append("- Rumour: ").Append(item.Kind.Title).Append(" in ").Append(SystemName(item.System)).Append(" (").Append(F(distance)).Append(" ly). Unconfirmed.\n");
        if(running.Count==0&&rumours.Length==0)text.Append("Nothing unusual right now.");
        return (Subject,text.ToString().TrimEnd(),"events");
    }
    private static string F(double value)=>value.ToString(value>=100?"0":"0.#",CultureInfo.InvariantCulture);
    private string SystemName(ulong system)=>name(system) is {Length:>0} found?found:system.ToString(CultureInfo.InvariantCulture);
    private static bool TryLy(string word,out double ly)
    {
        ly=DefaultLy;
        if(!double.TryParse(word.TrimEnd('l','y'),NumberStyles.Float,CultureInfo.InvariantCulture,out var value)||!double.IsFinite(value)||value<=0)return false;
        ly=Math.Min(MaximumLy,value);return true;
    }
    private string Row(DirectorEvent item,double distance,long now)
    {
        var text=new StringBuilder(item.Kind.Title).Append(" in ").Append(SystemName(item.System)).Append(" (").Append(F(distance)).Append(" ly), ").Append(item.Tier.ToString().ToLowerInvariant());
        var hours=(now-item.Onset)/3600;
        text.Append(", since ").Append(hours<1?"under an hour":hours+" h").Append(" ago");
        if(peek(item.System) is {} system&&director.MarketShocks is {} shocks)
        {
            var target=item.Kind.Scope==DirectorScope.Market?shocks.Target(item,system,reference):system.Markets.FirstOrDefault(DirectorShocks.TradeGrade);
            if(target is not null)
            {
                var goods=Enumerable.Range(0,item.Kind.Effects.Count).SelectMany(index=>shocks.Goods(item,index,target,system,reference)).Distinct().Take(4).Select(good=>reference.Name(good)).ToArray();
                if(item.Kind.Scope==DirectorScope.Market)text.Append(", ").Append(target.Name);
                if(goods.Length>0)text.Append(", goods: ").Append(string.Join(", ",goods));
            }
        }
        return text.Append('.').ToString();
    }

    /// <summary>The developer commands: Administrator accounts with <c>online.director.devCommands</c> only.</summary>
    internal (string Subject,string Body,string Outcome) Director(AccountState account,string[] words,long now)=>Director(Here(account),account.Role==AccountRoles.Administrator,words,now,Docked(account));
    /// <summary>The market the commander is docked at or stands in (0: none).</summary>
    private static ulong Docked(AccountState account)=>account.NativeSave is {} save?NativeTaxiServices.CommanderMarket(save.ExportCurrent(account))??0:0;
    /// <param name="docked">The commander's market (0: none): a developer spawn is aimed at it.</param>
    internal (string Subject,string Body,string Outcome) Director(ulong here,bool administrator,string[] words,long now,ulong docked=0)
    {
        if(!director.Settings.DevCommands)return (Subject,"The director developer commands are off on this server (server.json online.director.devCommands).","off");
        if(!administrator)return (Subject,"The director commands are for server administrators.","denied");
        return words switch
        {
            ["preview",..]=>Preview(here,words[1..],now),
            ["status",..]=>Status(here,now),
            ["spawn",var kind,..]=>Spawn(here,kind,words[2..],now,docked),
            ["end",var id]=>End(id,now),
            ["twist",var id,..]=>Twist(id,words[2..],now),
            _=>(Subject,"Usage: /director preview [ly] [days]; /director status; /director spawn <kind> [tier] [shape]; /director end <id>; /director twist <id> [escalate|reverse|spread|resolve|aftershock]. Kinds: "+string.Join(", ",director.Table.Kinds.Select(kind=>kind.Id))+".","usage"),
        };
    }
    private (string,string,string) Preview(ulong here,string[] args,long now)
    {
        var ly=DefaultLy;var days=DefaultPreviewDays;
        if(args.Length>0&&!TryLy(args[0],out ly))return (Subject,"Usage: /director preview [ly] [days]","usage");
        if(args.Length>1)
        {
            if(!double.TryParse(args[1],NumberStyles.Float,CultureInfo.InvariantCulture,out var parsed)||!double.IsFinite(parsed)||parsed<=0)return (Subject,"Usage: /director preview [ly] [days]","usage");
            days=Math.Min(MaximumPreviewDays,parsed);
        }
        if(director.Point(here) is not {} point)return (Subject,"Your position is not known to the event index yet; try again in a minute.","no-position");
        var hour=Math.DivRem(now,3600).Quotient;
        var upcoming=director.Candidates(point,ly,hour,hour+(long)Math.Ceiling(days*24)).ToArray();
        var real=upcoming.Where(entry=>!entry.Event.IsFalse).ToArray();
        var tiers=Enum.GetValues<DirectorTier>().Select(tier=>tier.ToString().ToLowerInvariant()+" "+real.Count(entry=>entry.Event.Tier==tier));
        var text=new StringBuilder("Next ").Append(F(days)).Append(" days within ").Append(F(ly)).Append(" ly: ").Append(real.Length).Append(" events (").Append(string.Join(", ",tiers)).Append(").\n");
        var groups=real.GroupBy(entry=>entry.Event.Kind.Id).OrderByDescending(group=>group.Count()).ThenBy(group=>group.Key,StringComparer.Ordinal).Select(group=>group.Key+" "+group.Count());
        text.Append("By kind: ").Append(string.Join(", ",groups)).Append('\n');
        foreach(var (item,distance) in real.Take(MaximumListed))
            text.Append("- in ").Append(F((item.Onset-now)/3600.0)).Append(" h: ").Append(item.Kind.Title).Append(", ").Append(SystemName(item.System)).Append(" (").Append(F(distance)).Append(" ly), ")
                .Append(item.Tier.ToString().ToLowerInvariant()).Append(", ").Append(item.Shape.ToString().ToLowerInvariant()).Append(", ").Append(item.DurationHours).Append(" h\n");
        if(real.Length>MaximumListed)text.Append("  and ").Append(real.Length-MaximumListed).Append(" more.\n");
        var rumours=upcoming.Count(entry=>entry.Event.IsFalse);
        if(rumours>0)text.Append(rumours).Append(" false rumour").Append(rumours==1?"":"s").Append(" (no event will follow).\n");
        return (Subject,text.ToString().TrimEnd(),"preview");
    }
    /// <summary>The stored relief of an event against its target (empty: none yet). The market follows from the next full hour; the event ends at <see cref="DirectorOptions.ResolveShare"/> of the target.</summary>
    private string Relief(string id)=>director.Realised?.Rows.FirstOrDefault(row=>row.Event.Id==id) is {Gap:>0} row?", relief "+row.Units.ToString(CultureInfo.InvariantCulture)+"/"+row.Gap.ToString(CultureInfo.InvariantCulture)+" t":"";
    private (string,string,string) Status(ulong here,long now)
    {
        if(director.Point(here) is not {} point)return (Subject,"Your position is not known to the event index yet; try again in a minute.","no-position");
        var cell=DirectorCell.At(point.X,point.Y,point.Z,director.Options.CellLy);
        var running=director.View?.Running(cell,now)??[];
        var mood=director.View?.Background.Mood(cell,Math.DivRem(now,3600).Quotient)??0;
        var text=new StringBuilder("Cell ").Append(cell).Append(": mood ").Append(mood.ToString("0.##",CultureInfo.InvariantCulture)).Append(", ").Append(running.Count).Append(" running here.\n");
        foreach(var item in running.Take(MaximumListed))text.Append("- ").Append(item.Id).Append(' ').Append(item.Kind.Id).Append(", ").Append(item.Tier.ToString().ToLowerInvariant()).Append(", ").Append(SystemName(item.System)).Append(item.Origin switch{'d'=>" (developer)",'f'=>" (near you)",'t'=>" (twist)",_=>""}).Append(Relief(item.Id)).Append('\n');
        return (Subject,text.ToString().TrimEnd(),"status");
    }
    private (string,string,string) Spawn(ulong here,string kindWord,string[] args,long now,ulong docked)
    {
        if(director.Table.Find(kindWord) is not {} kind)return (Subject,"Unknown kind. Kinds: "+string.Join(", ",director.Table.Kinds.Select(item=>item.Id))+".","usage");
        var tier=DirectorTier.Notable;DirectorShape? shape=null;
        foreach(var arg in args)
        {
            if(DirectorKindTable.ParseTier(arg) is {} parsedTier)tier=parsedTier;
            else if(DirectorKindTable.ParseShape(arg) is {} parsedShape)shape=parsedShape;
            else return (Subject,"Usage: /director spawn <kind> [minor|notable|major|crisis] [spike|step|ramp|double]","usage");
        }
        if(director.Spawn(kind,here,tier,shape,now,docked) is not {} item)return (Subject,"Your system is not known to the event index.","no-position");
        return (Subject,"Spawned "+kind.Id+" ("+tier.ToString().ToLowerInvariant()+", "+item.Shape.ToString().ToLowerInvariant()+") in "+SystemName(item.System)+" until "+Clock(item.End)+". "
            +Where(item,docked,now)+"End it with /director end "+item.Id[^8..]+".","spawned");
    }
    private static string Clock(long unix)=>DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'",CultureInfo.InvariantCulture);
    /// <summary>The station a spawn hit, its goods and the time the station's next price window starts (known only for a system whose shard is loaded, as the commander's is).</summary>
    private string Where(DirectorEvent item,ulong docked,long now)
    {
        const string Unknown="A market takes it from its next price window (at most 6 hours). ";
        if(item.Kind.Effects.Count==0||peek(item.System) is not {} system||director.MarketShocks is not {} shocks)return Unknown;
        var target=item.Kind.Scope==DirectorScope.Market?shocks.Target(item,system,reference):system.Market(docked) is {} here&&DirectorShocks.TradeGrade(here)?here:system.Markets.FirstOrDefault(DirectorShocks.TradeGrade);
        if(target is null)return "No station here has the goods for it, so no market moves. ";
        var goods=Enumerable.Range(0,item.Kind.Effects.Count).SelectMany(index=>shocks.Goods(item,index,target,system,reference)).Distinct().Take(6).Select(good=>reference.Name(good)).ToArray();
        var options=EconomyModelOptions.Default;
        var next=MarketModel.WindowStart(now*1000+MarketModel.RepricePeriod(target.MarketId,options),target.MarketId,options);
        return "Station: "+target.Name+". Goods: "+(goods.Length>0?string.Join(", ",goods):"none")+". It takes effect at "+(next is {} ms?Clock(ms/1000+1):"its next price window")+". ";
    }
    private (string,string,string) End(string id,long now)=>director.EndDev(id,now)
        ?(Subject,"Ended "+id+". Each market returns at its next price window.","ended"):(Subject,"No developer event with that id. Background events end by their own shape.","unknown");
    private (string,string,string) Twist(string id,string[] args,long now)
    {
        if(director.Realised is not {} realised)return (Subject,"Twists need the stored layer (server.json online.director.realised).","off");
        DirectorTwistKind? wanted=null;
        if(args.Length>0)
        {
            if(!Enum.TryParse<DirectorTwistKind>(args[0],true,out var parsed)||!Enum.IsDefined(parsed))return (Subject,"Usage: /director twist <id> [escalate|reverse|spread|resolve|aftershock]","usage");
            wanted=parsed;
        }
        return realised.ForceTwist(id,wanted,now) is {} outcome
            ?(Subject,"Twist: "+outcome.ToString().ToLowerInvariant()+". It takes effect at the next full hour.","twisted")
            :(Subject,"No stored event with that id can twist (it may have twisted already, or it is at the chain limit).","unknown");
    }
}
