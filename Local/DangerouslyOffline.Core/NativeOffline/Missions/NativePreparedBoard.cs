using System.Security.Cryptography;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

internal static partial class NativeMissionServices
{
    internal static void NewSoloVisit(AccountState account)
    {
        if(account.NativeMissions is {} ledger)ledger.Board=null;
    }

    /// <summary>One speculative board per solo host. Prepared under StateStore.Read, never published by a timer.
    /// Only the next eligible request can install it in the commander's transaction. A mismatch costs a normal build.</summary>
    internal sealed class PreparedStationBoard
    {
        private sealed record Draft(uint Previous,uint Next,NativeMissionBoard Board,ulong[] Givers,string Pilot);
        private Draft? draft;
        internal bool Ready=>Volatile.Read(ref draft)!=null;
        internal int Adopted{get;private set;}
        private static string Key(AccountState account)
        {
            // Exclude transient credits, ship controls, play time and other changes that do not alter offers.
            var profile=account.NativeProfile;
            return string.Join('|',NativeGameLanguage.Russian(account),account.NativePowerplay.PowerId,
                string.Join(',',profile.SystemPermits),string.Join(',',profile.RegionPermits),JsonSerializer.Serialize(profile.Ranks,Wire.Json),JsonSerializer.Serialize(account.NativeReputation,Wire.Json),
                JsonSerializer.Serialize(account.NativeShadowBroker,Wire.Json),
                string.Join(',',account.NativeSave!.Snapshot.Vessels.Select(v=>v.Location.Address&FactionIdentity.SystemMask)),
                string.Join(',',account.NativeMissions.Active.Select(m=>$"{m.MissionId}:{m.State}")));
        }

        internal string Build(AccountState account,INativeMissionWorld world,ulong requested,long now,NativeMissionGate gate,NativeRankPolicy ranks,bool staged=false)
        {
            if(account.NativeSave is not {} save||save.Profile.CurrentSystem is not (>0 and var system))return "no-commander";
            var market=NativeTaxiServices.CommanderMarket(save.ExportCurrent(account))??requested;
            if(market==0||NativeMissionCatalogue.Covers(market)||world.System(system)?.Market(market) is null||
                world.Factions(system) is not {} factions)return "no-market";
            var ids=factions.Where(VisibleGiver).Select(f=>f.Id).ToArray();
            if(ids.Length==0)return "no-givers";
            var query=new EdServerMissionQuery(0,market,system,0,"en",false,[],true,ids,true);
            var ledger=account.NativeMissions;
            var copy=new NativeMissionLedger{LastBoard=ledger.LastBoard,Active=ledger.Active};
            using var display=NativeMissionDisplay.Scope(NativeGameLanguage.Russian(account),world);
            var board=Generate(account,copy,query,world,system,market,now,RandomNumberGenerator.GetBytes,gate,
                NativeMissionTestMode.Off,!staged,ranks,world.PermitLock(account),new NativeBoardBudget(NativeBoardBudget.WarmLimit));
            if(board.Offers.Count==0)return "empty";
            Volatile.Write(ref draft,new Draft(ledger.LastBoard,copy.LastBoard,board,ids,Key(account)));
            return "warmed";
        }

        internal NativeMissionBoard? Take(AccountState account,INativeMissionWorld world,EdServerMissionQuery query,ulong system,
            long now,NativeMissionGate gate,NativeRankPolicy ranks)
        {
            var pending=Interlocked.Exchange(ref draft,null);
            if(pending is null)return null;
            var board=pending.Board;
            var age=now-board.Generated;
            var next=account.NativeMissions;
            string? Miss()
            {
                if(next.LastBoard!=pending.Previous||board.System!=system||board.Market!=query.Market)return "visit";
                if(age<0||age>=BoardSeconds||board.Offers.Any(o=>o.Expiry<=now||o.ListedUntil!=0&&o.ListedUntil<=now))return "age";
                if(pending.Pilot!=Key(account))return "pilot";
                if(board.VanillaLike!=world.VanillaLike)return "payout";
                if(NativeMissionCatalogue.Covers(query.Market))return "catalogue";
                var inScope=Givers(world.Factions(system)??[],query.ScopeIds);
                if(!inScope.Select(f=>f.Id).SequenceEqual(pending.Givers))return "scopes";
                if(gate.Enabled(NativeNavyPromotions.Family)&&(board.PromotionSignature!=NativeNavyPromotions.Signature(account,ranks,inScope)
                    ||NativeNavyPromotions.UnfitShipment(account,board,gate)))return "promotion";
                if(NativeMissionFamilies.Enabled(gate).Any(ReadsConflicts)&&board.ConflictSignature!=
                    NativeMassacreConflictFamily.Signature(NativeMassacreConflictFamily.Conflicts(world,system)))return "war";
                return null;
            }
            var reason=Miss();
            OfflineDiagnostics.Current?.Write("info","missions","board.prepared","Station board preparation checked.",
                new Dictionary<string,string?>{["result"]=reason??"hit",["ageSeconds"]=age.ToString(),["offers"]=board.Offers.Count.ToString()});
            if(reason!=null)return null;
            // A populated background draft gets a full visit even if some optional tour stops were cold.
            // The short retry is for synchronous fallback while the draft is still being built.
            // Keep every individual offer's absolute deadline.
            board.ValidUntil=now+BoardSeconds;
            board.Generated=now;
            next.LastBoard=pending.Next;
            Adopted++;
            return board;
        }
    }
}
