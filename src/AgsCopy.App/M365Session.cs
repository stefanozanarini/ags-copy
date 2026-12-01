using System.Windows;
using System.Windows.Interop;
using AgsCopy.Core.Ipc;
using AgsCopy.Core.Sync;
using Microsoft.Identity.Client;

namespace AgsCopy.App;

/// <summary>
/// The GUI's side of Microsoft 365: the service's accounts by name, and the interactive sign-in whose
/// token cache goes to the service, which keeps it and signs in silently from then on.
/// </summary>
public static class M365Session
{
    private static Dictionary<string, M365Account> _accounts = [];

    /// <summary>Account labels by id, as last read from the service.</summary>
    public static IReadOnlyDictionary<string, string> Names => _accounts.ToDictionary(a => a.Key, a => a.Value.Label);

    public static IReadOnlyCollection<M365Account> Accounts => _accounts.Values;

    public static string? Name(string? id) => id != null && _accounts.TryGetValue(id, out var a) ? a.Label : null;

    public static async Task<IReadOnlyCollection<M365Account>> RefreshAsync()
    {
        var list = await PipeClient.CallAsync<List<M365Account>>(Commands.M365Accounts) ?? [];
        _accounts = list.ToDictionary(a => a.Id);
        return Accounts;
    }

    /// <summary>
    /// Signs in in the system browser (MFA and Conditional Access included) with the customer's app, and
    /// returns what the service needs to keep the access: the account and MSAL's token cache.
    /// </summary>
    /// <param name="readOnly">An account for job sources: it asks only for the permissions to read.</param>
    public static async Task<M365SaveRequest> SignInAsync(Window owner, string tenantId, string clientId, bool readOnly, string? loginHint, CancellationToken ct)
    {
        var app = M365.PublicClient(tenantId, clientId);
        byte[]? cache = null;
        app.UserTokenCache.SetAfterAccess(a =>
        {
            if (a.HasStateChanged) cache = a.TokenCache.SerializeMsalV3();
        });
        var request = app.AcquireTokenInteractive(M365.UserScopes(readOnly))
            .WithParentActivityOrWindow(new WindowInteropHelper(owner).Handle)
            .WithUseEmbeddedWebView(false);
        request = string.IsNullOrWhiteSpace(loginHint) ? request.WithPrompt(Prompt.SelectAccount) : request.WithLoginHint(loginHint.Trim());
        var result = await request.ExecuteAsync(ct);
        return new M365SaveRequest
        {
            Account = new M365Account
            {
                Kind = M365AccessKind.User,
                TenantId = tenantId.Trim(),
                ClientId = clientId.Trim(),
                ReadOnly = readOnly,
                UserName = result.Account.Username,
                HomeAccountId = result.Account.HomeAccountId.Identifier,
            },
            TokenCache = cache == null ? null : Convert.ToBase64String(cache),
        };
    }
}
