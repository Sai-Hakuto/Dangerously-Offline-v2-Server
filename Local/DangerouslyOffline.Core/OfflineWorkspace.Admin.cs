using DangerouslyOffline.Core.Settings;

namespace DangerouslyOffline.Core;

public sealed partial class OfflineWorkspace
{
    /// <summary>
    /// The server admin route (docs/SERVER-ADMIN-TAB.md): credentials as for <c>connect</c> (<see cref="LoginAsync"/>, same refusal, same throttle), the session token logged
    /// out at once, and the Administrator role required. Returns the account id; correct credentials without the role end in <see cref="AdminDeniedException"/>.
    /// </summary>
    public async Task<string> AdministratorAccountAsync(string email, string password, string? client = null)
    {
        var login = await LoginAsync(email, password, client).ConfigureAwait(false);
        var token = login["token"]!.GetValue<string>();
        try
        {
            var id = login["account"]!["id"]!.GetValue<string>();
            return await store.Read(state =>
            {
                if (!state.Accounts.TryGetValue(id, out var account) || account.Disabled) throw new LocalSessionException(DangerouslyOffline.Client.AppText.Get("OfflineWorkspace.Text385"));
                if (account.Role != AccountRoles.Administrator) throw new AdminDeniedException();
                return id;
            }).ConfigureAwait(false);
        }
        finally { Logout(token); }
    }
}
