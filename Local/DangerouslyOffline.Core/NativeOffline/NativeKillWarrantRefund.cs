using System.Globalization;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// 4.5 Kill Warrant Scanner refund (docs/v2 LAW-AND-DISORDER-RULES.md section 12: "Existing KWS modules are refunded in credits (to the squadron
/// bank if the ship is there)"). For a 337337 commander every owned <c>Hpt_CrimeScanner_*</c> module (<see cref="NativeReferencePrices.WithdrawnIn45"/>),
/// fitted on any ship or held in module storage, is removed and its recorded value credited:
/// <list type="bullet">
/// <item>fitted: the module's recorded <see cref="NativeModuleSnapshot.Value"/>; the ship's recorded module value drops by it, as an outfitting sale;</item>
/// <item>stored: the entry's recorded <see cref="NativeStoredModule.Value"/>, the amount a sale from storage credits.</item>
/// </list>
/// <para>POLICY (where the money goes): a module on a ship docked at, or stored at, the commander's own squadron's carrier goes to the local squadron
/// bank (<see cref="NativeSquadronBank"/>, credits only); everything else, and everything when the commander is in no imported squadron, goes to the
/// commander's credits with one wallet row (<see cref="WalletSource"/>).</para>
/// <para>POLICY (when): the main-menu window only (OfflineGameData.Dispatch, no game session selected), like the other settlements: the client
/// re-reads the commander and its ships after it, so the balance never changes in flight. Idempotent without a marker: a run removes every scanner it
/// refunds, so a second run finds nothing and changes nothing; a scanner the commander still owns later (a re-import) is refunded then.</para>
/// Legacy (334925) commanders keep their scanners: nothing runs.
/// </summary>
internal static class NativeKillWarrantRefund
{
    /// <summary>The wallet row source (NativeWallet.RowLabel renders it in English).</summary>
    internal const string WalletSource="kws.refund";

    /// <summary>What a run refunded: modules removed, credits to the commander, credits to the squadron bank.</summary>
    internal sealed record Result(int Modules,long Commander,long Squadron);

    /// <summary>
    /// Removes and refunds the commander's Kill Warrant Scanners (see the type). Returns null when nothing was owned or the commander is legacy.
    /// Throws on a refused commit; the caller restores the account (nothing is half applied: the save, inventory and bank move in one commit).
    /// </summary>
    internal static Result? Apply(AccountState account,long? now=null)
    {
        if(account.NativeSave is null||!NativeContentBuild.LawAndDisorder(account))return null;
        var save=NativeStationModel.Current(account);
        static bool Scanner(NativeModuleSnapshot? module)=>module is not null&&NativeReferencePrices.WithdrawnIn45(module.Name);
        if(!save.Snapshot.Vessels.Any(ship=>ship.Modules.Any(slot=>Scanner(slot.Module)))&&!save.StoredModules.Any(entry=>Scanner(entry.Module)))return null;
        var squadronMarket=SquadronMarket(account);
        long commander=0,squadron=0;var count=0;
        void Credit(ulong? market,long value)
        {
            count++;
            if(squadronMarket is {} id&&market==id)squadron=checked(squadron+value);else commander=checked(commander+value);
        }
        var changed=new List<string>();
        var vessels=save.Snapshot.Vessels.Select(ship=>
        {
            var scanners=ship.Modules.Where(slot=>Scanner(slot.Module)&&NativeShipyardServices.Removable(slot.Name)).ToArray();
            if(scanners.Length==0)return ship;
            long removed=0;
            foreach(var slot in scanners){var value=checked((long)slot.Module!.Value);removed=checked(removed+value);Credit(ship.MarketLocation?.MarketId,value);}
            changed.Add(ship.Name);
            return ship with{Modules=ship.Modules.Select(slot=>scanners.Any(scanner=>scanner.Name==slot.Name)?slot with{Module=null}:slot).ToArray(),
                Value=ship.Value with{Modules=(ulong)Math.Max(0,(long)ship.Value.Modules-removed)}};
        }).ToArray();
        // The storage high-water mark is read before any entry leaves (NativeStoredModule.HighWater): a removed id is never handed out again.
        var highWater=NativeStoredModule.HighWater(save);
        var storage=new List<NativeStoredModule>();
        foreach(var entry in save.StoredModules)
        {
            if(!Scanner(entry.Module)){storage.Add(entry);continue;}
            Credit(entry.MarketId,entry.Value);
        }
        if(count==0)return null;
        var credits=checked(save.Snapshot.Credits+commander);
        var bank=squadron>0?checked((NativeSquadronBank.Balance(account)??0)+squadron):0;
        if(bank>NativeStationModel.MaximumCredits)throw new NativeDataException(409,"The squadron bank would exceed the private credit bound.");
        // As an outfitting sale: an emptied hardpoint of the hull stays optional (NativeShipyardServices sell).
        var catalogue=save.Catalogue with{Ships=save.Catalogue.Ships.Select(definition=>!changed.Contains(definition.Name)?definition
            :definition with{Modules=definition.Modules.Select(rule=>NativeShipyardServices.Removable(rule.Name)?rule with{RequiredModule=false}:rule).ToArray()}).ToArray()};
        var candidate=save with{Snapshot=save.Snapshot with{Credits=credits,Vessels=vessels},StoredModules=storage,StorageSlotHighWater=highWater,Catalogue=catalogue};
        // The menu reloads this inbox on login. Attach the receipt to the same commit as the removal.
        var ru=NativeGameLanguage.Of(account)=="ru";
        var subject=ru?"Возврат за сканеры ордеров на убийство":"Kill Warrant Scanner refund";
        var lines=new List<string>{
            ru?"Сканеры ордеров на убийство сняты с продажи в версии 4.5.":"Kill Warrant Scanners were withdrawn in version 4.5.",
            ru?$"Снято модулей: {count}":$"Modules removed: {count}",
            ru?$"Зачислено пилоту: {commander} кр.":$"Commander credited: {commander} CR"
        };
        if(squadron>0)lines.Add(ru?$"В банк эскадры: {squadron} кр.":$"Squadron bank credited: {squadron} CR");
        var mail=NativeInboxMessage.Create(save.Inbox,now??DateTimeOffset.UtcNow.ToUnixTimeSeconds(),0,subject,string.Join("\n",lines))
            with{From=NativeChatCommands.Sender,MissionId=0};
        try
        {
            var keep=save.Inbox.Where(m=>!m.Read||m.MissionId is >0).Select(m=>m.Id).ToHashSet();
            candidate=candidate with{Inbox=NativeInboxMessage.Prepend(save.Inbox,mail,keep)};
        }
        catch(ArgumentException error)
        {
            OfflineDiagnostics.Current?.Write("warning","business.shipyard","kws.receipt.full",
                "No room for the scanner receipt. Refund retained.",exception:error);
        }
        NativeStationModel.Commit(account,candidate);
        if(squadron>0)NativeSquadronBank.Set(account,bank);
        NativeWallet.Record(account,commander,NativeWallet.Ships,WalletSource,
            "Возврат за сканер ордеров на убийство (снят с продажи в 4.5)"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        OfflineDiagnostics.Current?.Write("info","business.shipyard","kws.refund","Kill Warrant Scanners refunded and removed (4.5).",new Dictionary<string,string?>
        {
            ["modules"]=count.ToString(CultureInfo.InvariantCulture),["commander"]=commander.ToString(CultureInfo.InvariantCulture),
            ["squadron"]=squadron.ToString(CultureInfo.InvariantCulture),
        });
        return new(count,commander,squadron);
    }

    /// <summary>The market of the commander's own squadron's carrier when the squadron bank exists, else null (no squadron refund).</summary>
    private static ulong? SquadronMarket(AccountState account)=>
        account.NativeProfile?.Squadron is {} squadron&&NativeSquadronBank.Balance(account) is not null
        &&account.NativeFleetCarrier?.SquadronCarrier is {} carrier&&carrier.SquadronId==squadron.Id?carrier.MarketId:null;
}
