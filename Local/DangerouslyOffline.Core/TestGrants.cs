using System.Globalization;

namespace DangerouslyOffline.Core;

/// <summary>What an owner test grant moves (TEST-CHEATS.md): the two balances, or the on-foot ship locker (fill-locker).</summary>
/// <summary>Powerplay: a Powerplay administrator command through the live inbox (NativePowerplayPledge.Admin), not a balance.</summary>
public enum TestGrantKind { Credits, Arx, Locker, Powerplay }

/// <summary>
/// The one balance step behind native/grant-credits, native/grant-arx and the live grant inbox (TEST CONVENIENCE for an owner's
/// private world). The caller owns authorization and runs this inside its store transaction. Credits move through the native save
/// commit when the account has a save (commander credits and savegame credits stay one value); ARX is server state only. Any change
/// is preceded by a profile backup (inventory-backups, no password material) and advances the commander revision once.
/// </summary>
internal static class TestGrants
{
    internal static long Maximum(TestGrantKind kind)=>kind switch
    {
        TestGrantKind.Credits=>NativeStationModel.MaximumCredits,TestGrantKind.Arx=>NativeArxLedger.MaximumBalance,
        _=>throw new InvalidDataException("fill-locker is not a balance grant.")
    };
    internal static long Balance(AccountState account,TestGrantKind kind)=>kind switch
    {
        TestGrantKind.Credits=>account.Commander.Credits,TestGrantKind.Arx=>account.NativeArx.TotalBalance,
        _=>throw new InvalidDataException("fill-locker is not a balance grant.")
    };
    private static string Bound(TestGrantKind kind)=>Maximum(kind).ToString("N0",CultureInfo.InvariantCulture);

    /// <summary>An added amount must be 1..maximum (checked before any transaction).</summary>
    internal static void RequireAmount(TestGrantKind kind,long amount)
    {
        if(amount<1||amount>Maximum(kind))
            throw new InvalidDataException((kind==TestGrantKind.Credits?"The credit grant must be 1..":"The ARX grant must be 1..")
                +Maximum(kind).ToString(CultureInfo.InvariantCulture)+".");
    }
    /// <summary>A target total must be 0..maximum.</summary>
    internal static void RequireTotal(TestGrantKind kind,long total)
    {
        if(total<0||total>Maximum(kind))
            throw new InvalidDataException((kind==TestGrantKind.Credits?"The credit total must be 0..":"The ARX total must be 0..")
                +Maximum(kind).ToString(CultureInfo.InvariantCulture)+".");
    }
    /// <summary>The balance after adding <paramref name="amount"/>; refused when it would pass the private bound.</summary>
    internal static long AddTarget(TestGrantKind kind,long before,long amount)
    {
        RequireAmount(kind,amount);
        if(before>Maximum(kind)-amount)
            throw new InvalidDataException(kind==TestGrantKind.Credits
                ?"The granted balance would exceed the private credit bound ("+Bound(kind)+")."
                :"The granted ARX balance would exceed the private bound ("+Bound(kind)+").");
        return before+amount;
    }
    /// <summary>
    /// Sets the balance to <paramref name="target"/> (0..maximum). An unchanged balance writes nothing (no backup, no revision).
    /// Returns the balance before and after, and the backup file name (null when unchanged).
    /// </summary>
    internal static (long Previous,long Current,string? Backup) Apply(StateStore store,AccountState account,TestGrantKind kind,long target)
    {
        RequireTotal(kind,target);
        var before=Balance(account,kind);
        if(target==before)return (before,before,null);
        var backup=store.BackupProfile(account);
        if(kind==TestGrantKind.Arx)
        {
            account.NativeArx.TotalBalance=checked((int)target);
            account.Commander.Revision=checked(account.Commander.Revision+1);
        }
        else if(account.NativeSave is {} native)
        {
            NativeWallet.Attribute(account,NativeWallet.Other,"test.grant","Тестовое начисление");
            var save=native.ExportCurrent(account);
            NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=target}});
        }
        else
        {
            account.Commander.Credits=target;
            account.Commander.Revision=checked(account.Commander.Revision+1);
        }
        return (before,Balance(account,kind),backup);
    }

    /// <summary>
    /// fill-locker (TEST-CHEATS.md section 6): tops every on-foot microresource of the catalogue up to <paramref name="quantity"/> in the imported
    /// ship locker within the POLICY capacity (NativeOnFootVendorServices.PlanLockerFill). The caller owns authorization and runs this inside its
    /// store transaction. A commander without any on-foot inventory (no import, no host-owned locker) is refused (nothing is invented: an empty suit list would change the
    /// savegame the client loads). Nothing to raise writes nothing (no backup, no revision); otherwise the candidate passes the import validator,
    /// then a profile backup is written, the locker assigned and the revision advanced once. Previous/Current are the locker's total units.
    /// </summary>
    internal static (long Previous,long Current,string? Backup,IReadOnlyList<LockerFillCategory> Categories) FillLocker(StateStore store,AccountState account,long quantity)
    {
        NativeOnFootVendorServices.RequireFillQuantity(quantity);
        var onFoot=account.NativeProfile.OnFoot
            ??throw new InvalidDataException("No on-foot inventory is held locally; import the profile's on-foot inventory first (PROFILE-IMPORT.md).");
        var (locker,categories,changed)=NativeOnFootVendorServices.PlanLockerFill(onFoot,(int)quantity);
        var before=categories.Sum(category=>category.UnitsBefore);var after=categories.Sum(category=>category.UnitsAfter);
        if(!changed)return (before,before,null,categories);
        var validated=NativeOnFootVendorServices.ValidatedLocker(onFoot,locker);
        var backup=store.BackupProfile(account);
        onFoot.ShipLocker=validated;
        account.Commander.Revision=checked(account.Commander.Revision+1);
        return (before,after,backup,categories);
    }
}
