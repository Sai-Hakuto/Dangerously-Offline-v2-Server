using System.Globalization;

namespace DangerouslyOffline.Core;

/// <summary>Powerplay UI invalidation. The transaction already owns every merit and reward.</summary>
internal static class NativePowerplayUpdates
{
    internal const string Progress="<powerplayAssignmentsUpdated></powerplayAssignmentsUpdated>";
    internal const string List="<powerplayAssignmentListUpdated></powerplayAssignmentListUpdated>";
    internal sealed record Snapshot(uint Power,int Turn,long Weekly,(long Id,long Value)[] Rows,(int Claimed,int Remaining) Packages);
    private static (int,int) PackageState(NativePowerplayLedger ledger)=>
        (ledger.ClaimedPackages.Count,ledger.PendingPackages?.Values.Sum(row=>row.Values.Sum())??0);
    internal sealed record Pending(uint User,string? Merit,string? Assignments)
    {
        internal void Publish(NativeServerAdminMessages queue)
        {
            // All three official scan reports (2026-10-30) sent these two messages in this order.
            if(Merit!=null)queue.Publish(User,Merit);
            if(Assignments!=null)queue.Publish(User,Assignments);
        }
    }

    internal static Snapshot? Before(AccountState account,string method)
    {
        if(method=="GET"||!NativeContentBuild.LawAndDisorder(account)||account.NativeUserId==0
            ||account.NativePowerplay is not {Assignments:not null} pp)return null;
        return new(pp.PowerId,pp.Turn,pp.MeritsThisTurn,pp.Assignments.Select(r=>(r.Id,r.Current)).ToArray(),PackageState(pp));
    }

    internal static Pending? After(AccountState account,Snapshot? before,int status,string path,
        IReadOnlyDictionary<string,string> fields,Func<ulong,NativePowerplayAssignments.Control?> control)
    {
        if(before is null||status is <200 or >=300)return null;
        var pp=account.NativePowerplay;
        if(path is NativePowerContactServices.PledgePath or NativePowerContactServices.UnpledgePath)
            return pp.PowerId==before.Power?null:new(account.NativeUserId,null,List);
        if(pp.PowerId==0||pp.PowerId!=before.Power)return null;
        // Ask for a fresh Powerplay list after a real claim. Never report a fake merit gain.
        if(path==NativePowerplayCarePackages.ClaimPath&&before.Packages!=PackageState(pp))
            return new(account.NativeUserId,null,List);
        bool rollover=before.Turn!=pp.Turn;
        long gain=pp.MeritsThisTurn-(rollover?0:before.Weekly);
        bool changed=!before.Rows.SequenceEqual(pp.Assignments.Select(r=>(r.Id,r.Current)));
        if(gain<=0&&!changed)return null;
        string? notice=null;
        if(gain>0)
        {
            var system=account.NativeSave!.Profile.CurrentSystem;
            if(path==NativePowerplayAssignments.ScanPath&&ulong.TryParse(fields.GetValueOrDefault("systemAddr"),
                NumberStyles.None,CultureInfo.InvariantCulture,out var scanned))system=scanned;
            var type=NativePowerplayMerits.Classify(pp.PowerId,control(system));
            string? source=type switch{
                NativePowerplayMerits.Class.Reinforcement=>"reinforcement",
                NativePowerplayMerits.Class.Undermining=>"undermining",
                NativePowerplayMerits.Class.Acquisition=>"acquisition",
                _=>null};
            if(source!=null)notice=$"<meritUpdate><qty>{gain.ToString(CultureInfo.InvariantCulture)}</qty><source>{source}</source></meritUpdate>";
        }
        // No fabricated gain on rollover. Progress-only changes still require a fresh progress GET.
        var update=rollover?List:changed?Progress:null;
        return notice==null&&update==null?null:new(account.NativeUserId,notice,update);
    }
}
