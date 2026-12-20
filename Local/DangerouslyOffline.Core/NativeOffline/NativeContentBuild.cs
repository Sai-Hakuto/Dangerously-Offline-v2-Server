namespace DangerouslyOffline.Core;

/// <summary>
/// Build gating of the 4.5 ("Law and Disorder", client 337337) content: the Copperhead (MediumSmuggler01), the new modules, the 4.5 resources
/// documents and the end of hot ships and modules (docs/v2/V2-CONTENT.md). The save's game version decides, exactly as for the crime model
/// (<see cref="NativeCrimeModels"/>): a 334925 (or older) client crashes on items it does not know, so it never sees any of this, and an account
/// without a save is legacy. Read per request, so a save imported from the other build switches at once.
/// </summary>
internal static class NativeContentBuild
{
    /// <summary>Whether <paramref name="account"/>'s client is build 337337 or later.</summary>
    internal static bool LawAndDisorder(AccountState account)=>LawAndDisorder(account.NativeSave);
    /// <summary>Whether <paramref name="save"/> was written by client 337337 or later (null: legacy).</summary>
    internal static bool LawAndDisorder(NativeCommanderSave? save)=>save?.Profile.GameVersion.Version>=NativeCrimeModels.Crime2Build;
}
