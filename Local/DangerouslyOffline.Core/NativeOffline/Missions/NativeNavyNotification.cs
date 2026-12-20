using DangerouslyOffline.Client;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>Notice of eligibility, separate from the client's actual rank-up popup. RPC78 also catches up
/// a commander who filled the bar before this feature. A transition must cross a grade boundary itself.</summary>
internal readonly record struct NativeNavyNotification(int Federal,int Imperial)
{
    internal static NativeNavyNotification? Before(AccountState account,byte method,NativeRankPolicy policy,NativeMissionGate? gate)
    {
        if(!policy.Enabled||method is not (NativeMissionServices.VariablesMethod or EdServerMissionBoardCodec.TransitionMethod)
            ||!(gate??NativeMissionGate.Committed).Enabled(NativeNavyPromotions.Family))return null;
        int Target(string navy)
        {
            var rank=account.NativeProfile.Ranks.GetValueOrDefault(navy);
            return NativeNavyPromotions.Due(account,policy,navy,rank)?rank+1:0;
        }
        return method==NativeMissionServices.VariablesMethod?default(NativeNavyNotification):new(Target("federation"),Target("empire"));
    }

    // Store the notice and its deduplication marker in the very same transaction as the mission reward.
    // An unavailable inbox must not prevent a turn-in. A subsequent login can retry the missing notice.
    internal bool Store(AccountState account,NativeRankPolicy policy,long now)
    {
        if(account.NativeSave is null)return false;
        try
        {
            var profile=account.NativeProfile;
            var inbox=account.NativeSave.Inbox;
            Dictionary<string,int>? issued=null;
            foreach(var (navy,rank) in NativeNavyPromotions.Pending(account,policy))
            {
                var next=rank+1;
                if(next==(navy=="federation"?Federal:Imperial)||profile.NotifiedNavyGrades?.GetValueOrDefault(navy)==next)continue;
                var russian=NativeGameLanguage.Russian(account);
                var federal=navy=="federation";
                var sender=russian?(federal?"Флот Федерации":"Имперский флот"):(federal?"Federal Navy":"Imperial Navy");
                var issuer=russian?(federal?"фракции Федерации":"имперской фракции"):(federal?"a Federal faction":"an Imperial faction");
                // Captured rankup_message_* announces a completed promotion. Eligibility is local text using
                // the client's rankup_label_*, mission_contract_rankup, station_services_missions_menu and relation_cordial.
                var label=NativeNavyPromotions.Label(navy,rank,russian);
                var subject=russian?"Доступно повышение":"Promotion available";
                var body=russian
                    ?$"Командир, у вас достаточно выслуги для повышения.\n\n{label}\n\nНа ближайшей станции откройте «Панель миссий». Возьмите у {issuer} курьерское, грузовое или боевое задание с отметкой «Повышение ранга». Завершите задание, чтобы получить новое звание."
                    :$"Commander, you have met the service requirements for promotion.\n\n{label}\n\nCheck the Mission Board at a nearby station. Take a courier, cargo or combat mission marked \"Rank Progression\" from {issuer}. Complete the mission to earn your new rank.";
                var mail=NativeInboxMessage.Create(inbox,Math.Max(0,now),0,subject,body) with{From=sender};
                inbox=NativeInboxMessage.Prepend(inbox,mail);
                (issued??=new())[navy]=next;
            }
            if(issued is null)return false;
            var save=NativeStationModel.Current(account);
            NativeStationModel.Commit(account,save with{Inbox=inbox});
            foreach(var (navy,next) in issued)(profile.NotifiedNavyGrades??=new())[navy]=next;
            return true;
        }
        catch(Exception error)when(error is NativeDataException or ArgumentException or InvalidOperationException or InvalidDataException or OverflowException)
        {
            OfflineDiagnostics.Current?.Write("warning","rank","navy.notice.failed","Could not store the navy promotion notice.",exception:error);
            return false;
        }
    }

    // Same inbox invalidation as server mail. Without a registered channel the next normal inbox fetch still shows it.
    internal static void Publish(OfflinePushHub? hub)
    {
        try{hub?.Push(NativeChatCommands.InboxPush,"{}");}
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","rank","navy.notice.push.failed","Could not refresh the inbox after a navy notice.",exception:error);
        }
    }
}
