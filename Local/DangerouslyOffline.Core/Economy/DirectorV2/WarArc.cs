namespace DangerouslyOffline.Core.Economy.DirectorV2;

// One episode is keyed by the BGS start occurrence, never by the faction pair alone.
internal sealed record WarArc(WarReading Last,int Ordinal,string Node);
internal sealed record WarStep(WarArc? State,StoryChange[] Changes,bool Replay=false);
internal static class WarStories
{
    internal static bool PairControls(WarReading r)=>r.Controller!=r.PreviousController&&
        ((r.Controller==r.A&&r.PreviousController==r.B)||(r.Controller==r.B&&r.PreviousController==r.A));

    internal static WarStep Observe(WarArc? arc,WarReading r,Participant reporter,bool alreadyActive=false)
    {
        if(!r.Observed)return new(arc,[]);
        if(arc?.Last==r)return new(arc,[],true);
        if(r.At<0||r.SystemId==0||r.A==r.B||string.IsNullOrWhiteSpace(r.A)||string.IsNullOrWhiteSpace(r.B)||
           string.IsNullOrWhiteSpace(r.WarId)||r.WonA<0||r.WonB<0||r.Fought<(long)r.WonA+r.WonB)
            throw new InvalidDataException("Invalid BGS observation.");
        if(arc is { Last:var old }&&(old.Ended||old.SystemId!=r.SystemId||old.WarId!=r.WarId||
            old.A!=r.A||old.B!=r.B||r.At<=old.At||r.WonA<old.WonA||r.WonB<old.WonB||r.Fought<old.Fought))
            throw new InvalidDataException("War episode changed identity, regressed or reopened.");

        int ordinal=arc?.Ordinal??0;
        var changes=new List<StoryChange>();
        string node=arc?.Node??"peace";
        void Change(string edge,string next,Beat? beat,string a,string b)
        {
            ordinal++;
            var copy=beat is {} value?new Bulletin(r.WarId,ordinal,r.At,value,r.SystemName,r.SystemName,
                a,b,"","",0,0,reporter.Name,reporter.Female,reporter.Character,r.WonA,r.WonB):null;
            changes.Add(new(r.WarId,ordinal,r.At,node,edge,next,"BGS",0,0,0,copy));
            node=next;
        }
        if(arc==null&&!r.Ended)
            Change(alreadyActive?"front.observed":"front.open","contested",alreadyActive?Beat.WarUpdate:Beat.WarStarted,r.A,r.B);
        else if(!r.Ended)
        {
            string next=r.WonA==r.WonB?"stalemate":r.WonA>r.WonB?"a.leading":"b.leading";
            // Record every change of initiative. A new bulletin needs a score movement or an established tie.
            if(arc!.Last.Fought!=r.Fought||arc.Last.WonA!=r.WonA||arc.Last.WonB!=r.WonB)
            {
                bool news=node!=next&&(r.WonA!=r.WonB||r.Fought>=2);
                Change("front."+next,next,news?Beat.WarUpdate:null,r.A,r.B);
            }
        }
        else
        {
            var edge=r.WonA==r.WonB?"draw":r.WonA>r.WonB?"a.won":"b.won";
            Change("result."+edge,"closed",Beat.Ceasefire,r.A,r.B);
            // A facility changing hands is insufficient evidence for a change of system control.
            if(PairControls(r))Change("control.transferred","closed",Beat.ControlChanged,r.Controller,r.PreviousController);
        }
        return new(new(r,ordinal,node),changes.ToArray());
    }
}
