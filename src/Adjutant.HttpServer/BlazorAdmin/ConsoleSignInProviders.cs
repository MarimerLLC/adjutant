using Adjutant.Auth;
using Adjutant.Core.Configuration;
using Adjutant.Core.Security;
using Microsoft.Extensions.Options;

namespace Adjutant.HttpServer.BlazorAdmin;

/// <summary>The provider settings that a user's binding depends on.</summary>
public sealed record ProviderBinding(string Authority, string ClientId);

/// <summary>Outcome of <see cref="ConsoleSignInProviders.SaveAsync"/>.</summary>
/// <param name="Error">An error to show, or null.</param>
/// <param name="UsersToRefuse">
/// When not zero, nothing was saved: this many users would be refused after the change, and the
/// administrator must confirm it first.
/// </param>
/// <param name="ValuesToClear">The values in <c>admin-users.json</c> to clear to let those users in again.</param>
public sealed record ProviderSaveResult(string? Error = null, int UsersToRefuse = 0, string ValuesToClear = "")
{
    public bool Saved => Error is null && UsersToRefuse == 0;
}

/// <summary>
/// Saves a console sign-in provider for the Settings page. Each user is bound to the authority and
/// the subject of their first sign-in, so a changed authority refuses every user that the provider
/// bound, and so does a changed Microsoft client ID, because Microsoft gives a user another subject
/// for each client ID. A change that would lock everyone out of the console is refused, and one
/// that refuses some users needs a confirmation.
/// </summary>
public sealed class ConsoleSignInProviders(
    IAdminUserStore users,
    IAdminAuthConfigurationService settings,
    IOptionsMonitor<AdminAuthConfiguration> adminAuth,
    ConsoleAudit audit,
    ConsoleChangeGate gate)
{
    internal const string LockOutMessage =
        "This would leave no way into the console: users are bound to the authority and the provider account of their " +
        "first sign-in, so no instance administrator could be sure to sign in with the new settings, and admin token " +
        "login would be off. Set admin token login to \"Always on\" first, then change the provider.";

    /// <param name="protectedSecret">The encrypted client secret, or null to keep the stored one.</param>
    /// <param name="confirmed">The settings for which the administrator accepted that users will be refused, or null.</param>
    public async Task<ProviderSaveResult> SaveAsync(
        ConsoleActor? actor,
        string scheme,
        string authority,
        string clientId,
        string? protectedSecret,
        ProviderBinding? confirmed = null,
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
            var authorityChanges = config.ChangesAuthority(scheme, authority);
            var subjectsChange = config.ChangesSubjects(scheme, clientId);
            if (subjectsChange)
                RecordCurrentClientId(scheme, config.GetProvider(scheme)!.ClientId!);

            if (authorityChanges || subjectsChange)
            {
                var current = users.List();
                if (!config.LocksOut(current) && config.ProviderChangeLocksOut(current, scheme, authority, clientId))
                    return new ProviderSaveResult(LockOutMessage);

                var refused = config.UsersRefusedBy(current, scheme, authority, clientId).Count;
                var isConfirmed = confirmed is not null &&
                                  AdminUserStore.NormalizeAuthority(confirmed.Authority) == normalized &&
                                  confirmed.ClientId.Trim() == clientId.Trim();
                if (refused > 0 && !isConfirmed)
                {
                    return new ProviderSaveResult(UsersToRefuse: refused, ValuesToClear:
                        (authorityChanges, subjectsChange) switch
                        {
                            (true, true) => "authority and subject",
                            (true, false) => "authority",
                            _ => "subject"
                        });
                }
            }

            await settings.SetProviderAsync(scheme, authority, clientId, protectedSecret, ct: ct);
            audit.SettingChanged(actor!, "sign-in provider " + scheme, "saved");
            // The next guarded change must see the new settings (ConsoleChangeGate).
            await gate.WaitForReloadAsync(c =>
                AdminUserStore.NormalizeAuthority(c.GetProvider(scheme)?.Authority) == normalized &&
                c.GetProvider(scheme)?.ClientId?.Trim() == clientId.Trim(), ct);
            return new ProviderSaveResult();
        }, ct);
    }

    /// <summary>
    /// Writes the client ID in use now to the records from before it was kept. After the change
    /// nothing else would show that their subjects belong to the old client ID, and they would
    /// wrongly count as able to sign in. It is only what is true now, so it is right also when
    /// the change is then refused.
    /// </summary>
    private void RecordCurrentClientId(string scheme, string clientId)
    {
        foreach (var user in users.List().Where(u =>
                     u.ClientId is null && string.Equals(u.Provider, scheme, StringComparison.OrdinalIgnoreCase)))
        {
            users.TryUpdate(user.Email, u => u with { ClientId = u.ClientId ?? clientId }, (_, _) => true);
        }
    }
}