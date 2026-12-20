namespace DangerouslyOffline.Core;

/// <summary>Carrier wallet and inactivity hooks of the owner management (CARRIER-WALLET.md); kept apart from the jump code for easy merges.</summary>
internal sealed partial class NativeCarrierManagement
{
    /// <summary>
    /// The inactivity horizon of this pre-pass at this host's clock and the last activity it is based on (<see cref="NativeCarrierActivity"/>).
    /// Read ONCE before the catch-ups and passed to each of them: a catch-up moves the NPC clock that stands in for an unstamped account.
    /// </summary>
    internal (long Horizon,long LastActivity) Horizon(AccountState account)
    {
        var now=clock();
        return (NativeCarrierActivity.SimulationHorizon(account,now),NativeCarrierActivity.LastActivity(account));
    }

    /// <summary>Game activity at this host's clock (<see cref="NativeCarrierActivity.Touch"/>); the last step of the pre-pass.</summary>
    internal void Touch(AccountState account,long? lastActivity=null)=>NativeCarrierActivity.Touch(account,clock(),lastActivity);

    /// <summary>The wallet view of <paramref name="carrier"/> at this host's clock (<see cref="NativeCarrierWalletReader.Read"/>).</summary>
    internal NativeCarrierWalletReader.View Wallet(NativeOwnedCarrier carrier,string period="7d",string kind="all",string? category=null,string? cursor=null,
        int limit=NativeCarrierWalletReader.DefaultLimit,Func<ulong,string?>? systemName=null)
        =>NativeCarrierWalletReader.Read(carrier,clock(),period,kind,category,cursor,limit,systemName);
}
