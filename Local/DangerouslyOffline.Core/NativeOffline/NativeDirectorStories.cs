using System.Globalization;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

internal sealed record DirectorWar(string Key,ulong System,string A,string B,int Fought,int WonA,int WonB,string Bloc="")
{
    internal bool Stalemate=>Fought>=2&&WonA==WonB;
}

// A chapter owns one ordinary director event. The path survives eviction of earlier chapters.
internal sealed record DirectorChapter(string Root,string Path,string Cause,string A="",string B="",string Finish="",string Front="",int PriorPercent=0)
{
    internal bool Wartime=>Front.Length>0;
    internal static bool WarId(string key)=>key.Length==24&&key.StartsWith("war:",StringComparison.Ordinal)&&key.AsSpan(4).IndexOfAnyExcept("0123456789abcdef")<0;
    internal bool Valid(string kind,DirectorKindTable table)
    {
        var path=Path.Split(',');
        return PriorPercent is >=0 and <=100&&Root.Length is >0 and <=64&&A.Length<=160&&B.Length<=160&&Wartime==(A.Length>0)&&Wartime==(B.Length>0)
            &&(!Wartime||WarId(Front))&&(!WarId(Root)||Root==Front)
            &&path.Length is >=1 and <=3&&path[^1]==kind&&path.Distinct(StringComparer.Ordinal).Count()==path.Length
            &&path.All(k=>table.Find(k)!=null)&&Cause is "war" or "incident" or "pressure" or "relief" or "stalemate" or "mobilisation"
            &&Finish is "" or "next" or "stoodDown" or "supplied" or "contained" or "expired";
    }
}

internal sealed partial class NativeDirectorRealised
{
    // Transitions are reusable across origins. A partial response redirects the next need to logistics.
    // Only select from kinds the target system can actually host. Never revisit a kind in one story.
    private static DirectorRegistry Registry=>DirectorRegistry.Bundled;

    private void AdvanceStories(Work work,DirectorEventView view,long now,IEnumerable<DirectorWar> active,Func<ulong,bool>? observes)
    {
        var galaxy=view.Background.Galaxy;
        var wars=active.DistinctBy(w=>w.Key).ToDictionary(w=>w.Key,StringComparer.Ordinal);
        // Remember the trigger across restarts even when its final bulletin has expired.
        work.StartedWars.IntersectWith(wars.Keys);
        foreach(var row in work.Rows.ToArray())
        {
            var item=row.Event;
            if(row.Chapter is null)
            {
                // Reserve half of these civil incidents for the ordinary twist engine.
                if(item.Origin=='f'&&row.Twist==0&&row.Depth==0&&item.Running(now)&&(Mix(item.Seed)&1)==0
                    &&item.Kind.Id is "mine.collapse" or "refinery.fire" or "convoy.raided" or "pirate.blockade")
                {
                    var index=work.Rows.IndexOf(row);
                    if(index>=0)work.Rows[index]=row with{Chapter=new(item.Id,item.Kind.Id,"incident")};
                }
                continue;
            }
            var chapter=row.Chapter;
            if(chapter.Finish.Length>0)continue;
            var indexNow=work.Rows.IndexOf(row);
            if(indexNow<0)continue;
            wars.TryGetValue(chapter.Front,out var war);
            if(war is not null)work.StartedWars.Add(war.Key);
            // An absent LRU entry is not a military result. Keep the existing chapter only to its own deadline.
            var unknown=chapter.Wartime&&war is null&&observes?.Invoke(item.System)==false;
            var ended=chapter.Wartime&&war is null&&!unknown;
            if(!ended&&item.End>now)continue;
            // A civilian supply chain can inherit a conflict without losing its original news thread.
            if(!chapter.Wartime&&row.How=='\0'&&work.Commanders.Any(p=>
                Distance(p.X,p.Y,p.Z,item.X,item.Y,item.Z)<=Options.FocusRadiusLy))
                war=wars.Values.Where(w=>w.System==item.System&&!work.StartedWars.Contains(w.Key))
                    .OrderBy(w=>w.Key,StringComparer.Ordinal).FirstOrDefault();
            var finish=row.How=='p'?"supplied":ended?"stoodDown":row.Relief>=0.25?"contained":"expired";
            var next=row.How=='\0'&&!ended&&!unknown&&now-item.End<RetainSeconds&&row.Depth<Math.Min(2,Options.ChainDepthMax)&&galaxy.Find(item.System) is {} target
                ?NextChapter(work,view,target,now,war,row):null;
            work.Rows[indexNow]=row with
            {
                Event=ended&&item.End>now?item with{EarlyEnd=Math.Max(item.Onset+1,now)}:item,
                Chapter=chapter with{Finish=next is null?finish:"next"}
            };
            work.Dirty=true;
            if(next is not null)
            {
                if(war is not null)work.StartedWars.Add(war.Key);
                Add(work,next,now);
            }
        }

        if(work.Commanders.Count==0)return;
        // At most one new war story per observed hour across the shared world. Ties use a stable conflict key.
        foreach(var war in wars.Values.OrderBy(w=>w.Key,StringComparer.Ordinal))
        {
            if(work.StartedWars.Contains(war.Key)||galaxy.Find(war.System) is not {} here||
                !work.Commanders.Any(p=>Distance(p.X,p.Y,p.Z,here.X,here.Y,here.Z)<=Options.FocusRadiusLy))continue;
            if(NextChapter(work,view,here,now,war,null) is not {} opening)continue;
            work.StartedWars.Add(war.Key);
            Add(work,opening,now);
            break;
        }
    }

    private DirectorStored? NextChapter(Work work,DirectorEventView view,DirectorSystem here,long now,DirectorWar? war,DirectorStored? prior)
    {
        if(owner.Excludes(here.Address)||!HasRoom(work,now)
            ||work.Rows.Any(r=>r.Event.System==here.Address&&r.Event.End>now)
            ||view.Running(DirectorCell.At(here.X,here.Y,here.Z,Options.CellLy),now).Any(e=>e.System==here.Address))return null;
        var chapter=prior?.Chapter;
        var depth=prior is null?0:prior.Depth+1;
        var seed=Mix((prior?.Event.Seed??ulong.Parse(war!.Key.AsSpan(4,16),NumberStyles.HexNumber,CultureInfo.InvariantCulture))^Options.Seed);
        var cause=prior is null?"war":prior.Relief>=0.25?"relief":war!=null&&!chapter!.Wartime?"mobilisation"
            :war?.Stalemate==true?"stalemate":"pressure";
        var choices=cause switch
        {
            "war" or "mobilisation" when war!.Stalemate=>Registry.Pools["siege"],
            "war" or "mobilisation" when war!.Bloc is "Empire" or "Federation" or "Alliance"=>
                Registry.Pools["opening"].Concat(Registry.Pools[war.Bloc]).ToArray(),
            "war" or "mobilisation"=>Registry.Pools["opening"],
            "relief"=>Registry.Pools["resupply"],
            "stalemate"=>Registry.Pools["siege"],
            _=>Registry.Links.GetValueOrDefault(prior!.Event.Kind.Id)??[]
        };
        var strength=cause=="relief"?0.18:depth==2?0.65:0.36;
        var tier=view.Background.TierOf(strength);
        var visited=chapter?.Path.Split(',')??[];
        var eligible=choices.Where(key=>!visited.Contains(key,StringComparer.Ordinal)
            &&!work.History.Any(e=>e.System==here.Address&&e.Kind==key&&now-e.Onset<Options.SameKindCooldownDays*86400L))
            .Select(owner.Table.Find).OfType<DirectorKind>().Where(kind=>DirectorBackground.Eligible(kind,here,tier)).ToArray();
        if(eligible.Length==0)return null;
        var kind=eligible[(int)(seed%(ulong)eligible.Length)];
        var root=chapter?.Root??war!.Key;
        var id=WorldEventLog.Id("arc",root,depth,kind.Id);
        var item=Build(id,kind,here,now,strength,tier,seed,'w') with{DurationHours=24,Shape=DirectorShape.Step};
        var cost=work.Rows.Where(r=>r.Event.Cell==item.Cell&&r.Event.End+RetainSeconds>now).Sum(r=>Options.TierCost[(int)r.Event.Tier]);
        if(cost+Options.TierCost[(int)tier]>Options.CellBudgetPerDay*Options.FocusBudgetBonus||!Paced(work,item,view.Background.Galaxy))return null;
        return new DirectorStored{Event=item,Depth=depth,Parent=prior?.Event.Id??"",
            Chapter=new(root,string.Join(',',visited.Append(kind.Id)),cause,war?.A??"",war?.B??"",Front:war?.Key??"",
                PriorPercent:prior?.Progress(Options.ResolveShare)??0)};
    }
}
