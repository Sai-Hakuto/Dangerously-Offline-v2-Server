using System.Globalization;
using DangerouslyOffline.Client;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// Copperheads sold for credits up to alpha f8169520 came without the planetary approach suite. Outfitting can never empty that slot, so an empty one on this
/// hull is that defect: it gets the suite at value 0. Idempotent without a marker. The other stock modules are not restored: the pilot may have sold them.
/// </summary>
internal static class NativeApproachSuiteRepair
{
    private const string Hull="MediumSmuggler01",Slot="PlanetaryApproachSuite",Suite="Int_PlanetApproachSuite_Advanced";
    private const uint SuiteId=128975719;

    /// <summary>Returns how many ships were repaired; throws on a refused commit, with the account unchanged.</summary>
    internal static int Apply(AccountState account)
    {
        static bool Bare(NativeShipSnapshot ship)=>ship.Name==Hull&&ship.Modules.Any(slot=>slot.Name==Slot&&slot.Module is null);
        if(account.NativeSave is not {} held||!NativeContentBuild.LawAndDisorder(account)||!held.Snapshot.Vessels.Any(Bare))return 0;
        var save=Current(account);var catalogue=save.Catalogue;
        var known=catalogue.Modules.FirstOrDefault(value=>value.Id==SuiteId);
        if(known is not null?known.Name!=Suite:catalogue.Modules.Any(value=>!value.MercVariant&&value.Name==Suite))return 0;   // the identity is bound otherwise
        if(known is null)catalogue=catalogue with{Modules=[..catalogue.Modules,new NativeModuleDefinition(SuiteId,Suite)]};
        var module=new NativeModuleSnapshot{Id=SuiteId,Name=Suite,Value=0,Excess=0,On=true,Priority=2,HealthMillion=FullHealth,Free=false};
        var repaired=save.Snapshot.Vessels.Count(Bare);
        var vessels=save.Snapshot.Vessels.Select(ship=>Bare(ship)
            ?ship with{Modules=ship.Modules.Select(slot=>slot.Name==Slot?slot with{Module=module}:slot).ToArray()}:ship).ToArray();
        Commit(account,save with{Snapshot=save.Snapshot with{Vessels=vessels},Catalogue=catalogue});
        OfflineDiagnostics.Current?.Write("info","business.shipyard","approach.suite.repair","Copperheads sold without the planetary approach suite got it.",
            new Dictionary<string,string?>{["ships"]=repaired.ToString(CultureInfo.InvariantCulture)});
        return repaired;
    }
}
