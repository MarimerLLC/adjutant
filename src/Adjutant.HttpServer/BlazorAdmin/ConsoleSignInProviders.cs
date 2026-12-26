using Adjutant.Auth;
using Adjutant.Core.Configuration;
using Adjutant.Core.Security;
using Microsoft.Extensions.Options;

namespace Adjutant.HttpServer.BlazorAdmin;

/// <summary>Outcome of <see cref="ConsoleSignInProviders.SaveAsync"/>.</summary>
/// <param name="Error">An error to show, or null.</param>
/// <param name="UsersToRefuse">
/// When not zero, nothing was saved: this many users would be refused after the change, and the
/// administrator must confirm it first.
/// </param>
public sealed record ProviderSaveResult(string? Error = null, int UsersToRefuse = 0)
{
    public bool Saved => Error is null && UsersToRefuse == 0;
}

/// <summary>
/// Saves a console sign-in provider for the Settings page. Each user is bound to the authority of
/// their first sign-in, so a changed authority refuses every user that the provider bound. A
/// change that would lock everyone out of the console is refused, and one that refuses some users
/// needs a confirmation.
/// </summary>
public sealed class ConsoleSignInProviders(
    IAdminUserStore users,
    IAdminAuthConfigurationService settings,
    IOptionsMonitor<AdminAuthConfiguration> adminAuth,
    ConsoleAudit audit,
    ConsoleChangeGate gate)
{
    internal const string LockOutMessage =
        "This would leave no way into the console: every user is bound to the authority of their first sign-in, " +
        "so no instance administrator could be sure to sign in through the new one, and admin token login would be off. " +
        "Set admin token login to \"Always on\" first, then change the authority.";

    /// <param name="protectedSecret">The encrypted client secret, or null to keep the stored one.</param>
    /// <param name="confirmedAuthority">The authority for which the administrator accepted that users will be refused, or null.</param>
    public async Task<ProviderSaveResult> SaveAsync(
        ConsoleActor? actor,
        string scheme,
        string authority,
        string clientId,
        string? protectedSecret,
        string? confirmedAuthority = null,
        CancellationToken ct = default)
    {
        if (!ConsoleAccess.IsInstanceAdmin(actor))
            return new ProviderSaveResult("Only an instance administrator can change the settings.");

        var normalized = AdminUserStore.NormalizeAuthority(authority);
        if (normalized is null)
            return new ProviderSaveResult("An authority is required.");

        return await gate.RunAsync(async () =>
        {
            var config = adminAuth.CurrentValue;
            if (config.ChangesAuthority(scheme, authority))
            {
                var current = users.List();
                if (!config.LocksOut(current) && config.AuthorityChangeLocksOut(current, scheme, authority))
                    return new ProviderSaveResult(LockOutMessage);

                var refused = config.UsersRefusedByAuthority(current, scheme, authority).Count;
                if (refused > 0 && AdminUserStore.NormalizeAuthority(confirmedAuthority) != normalized)
                    return new ProviderSaveResult(UsersToRefuse: refused);
            }

            await settings.SetProviderAsync(scheme, authority, clientId, protectedSecret, ct: ct);
            audit.SettingChanged(actor!, "sign-in provider " + scheme, "saved");
            // The next guarded change must see the new authority (ConsoleChangeGate).
            await gate.WaitForReloadAsync(c =>
                AdminUserStore.NormalizeAuthority(c.GetProvider(scheme)?.Authority) == normalized, ct);
            return new ProviderSaveResult();
        }, ct);
    }
}