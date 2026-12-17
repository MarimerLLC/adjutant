using Adjutant.Core.Security;

namespace Adjutant.Core.Configuration;

/// <summary>
/// Sign-in configuration for the Blazor admin console, bound from the top-level
/// <c>AdminAuth</c> section (a sibling of <c>Adjutant</c>, not a child of it, so the
/// server's own identity settings stay separate from the mailbox accounts it serves).
/// </summary>
public class AdminAuthConfiguration
{
    /// <summary>
    /// Email addresses permitted to sign in. An entry beginning with <c>@</c> matches a whole
    /// domain. An empty list means nobody is allowed yet and the first successful sign-in must
    /// go through the claim flow.
    /// </summary>
    public List<string> AllowedEmails { get; set; } = [];

    /// <summary>
    /// Whether the admin token may be used as a password on the console login page.
    ///
    /// Null (the default) resolves to true while the server has no reachable instance
    /// administrator (see <see cref="HasReachableInstanceAdmin"/>), and false while it has one.
    /// A member's sign-in does not turn it off: a member cannot manage the server. Configuring a
    /// provider is not enough: a provider saved with a mistake would otherwise remove the only
    /// way back into the console to fix it. Set
    /// explicitly to override — <c>true</c> to keep it after a provider sign-in has worked,
    /// <c>false</c> to remove it before one has.
    /// </summary>
    public bool? AllowTokenLogin { get; set; }

    /// <summary>
    /// OIDC providers keyed by scheme name (<c>google</c>, <c>microsoft</c>). A provider whose
    /// entry is missing or incomplete is treated as unconfigured and offered to nobody.
    /// </summary>
    public Dictionary<string, AdminAuthProviderConfiguration> Providers { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns the provider entry for a scheme, or null when absent.</summary>
    public AdminAuthProviderConfiguration? GetProvider(string scheme) =>
        Providers.TryGetValue(scheme, out var provider) ? provider : null;

    /// <summary>Scheme names that are fully configured and can be offered on the login page.</summary>
    public IEnumerable<string> ConfiguredProviderSchemes() =>
        Providers.Where(p => p.Value.IsConfigured).Select(p => p.Key);

    /// <summary>
    /// Resolves the tri-state <see cref="AllowTokenLogin"/>. Automatic resolution keeps the token
    /// while no provider is configured (a fresh server, or every provider removed later) and
    /// while no instance administrator can sign in with one of them.
    /// </summary>
    /// <param name="oidcSignInRecorded">
    /// Whether an instance administrator can sign in with a configured provider. See
    /// <see cref="HasReachableInstanceAdmin"/> and <see cref="IsTokenLoginAllowed(IAdminUserStore)"/>.
    /// </param>
    public bool IsTokenLoginAllowed(bool oidcSignInRecorded) =>
        AllowTokenLogin ?? (!oidcSignInRecorded || !ConfiguredProviderSchemes().Any());

    /// <summary>
    /// <see cref="IsTokenLoginAllowed(bool)"/> for the users in <paramref name="users"/>: the
    /// token stays while no instance administrator can sign in with a provider.
    /// </summary>
    public bool IsTokenLoginAllowed(IAdminUserStore users) =>
        IsTokenLoginAllowed(HasReachableInstanceAdmin(users.List()));

    /// <summary>
    /// True when at least one user is a reachable instance administrator: enabled, an instance
    /// administrator, still on the allow-list, and signed in before through a provider that is
    /// configured now. Such a user can always get back into the console without the token.
    /// </summary>
    /// <param name="users">The users to count, for example the list after a planned change.</param>
    /// <param name="allowedEntries">The allow-list to use; <see cref="AllowedEmails"/> when null.</param>
    /// <param name="providerSchemes">The configured providers to use; the current ones when null.</param>
    public bool HasReachableInstanceAdmin(
        IEnumerable<AdminUser> users,
        IReadOnlyCollection<string>? allowedEntries = null,
        IEnumerable<string>? providerSchemes = null)
    {
        var entries = allowedEntries ?? AllowedEmails;
        var schemes = (providerSchemes ?? ConfiguredProviderSchemes()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return users.Any(user =>
            user is { Enabled: true, EffectiveRole: UserRole.InstanceAdmin, HasSignedIn: true } &&
            schemes.Contains(user.Provider) &&
            AdminEmailAllowList.IsAllowed(user.Email, entries));
    }

    /// <summary>
    /// True when at least one enabled instance administrator is on the allow-list, whether or not
    /// they have signed in yet or can sign in with a configured provider. While one exists, no
    /// new user is promoted automatically: the administrator can sign in (or use the admin
    /// token) and give roles. Compare <see cref="HasReachableInstanceAdmin"/>, which decides only
    /// whether the token is still needed.
    /// </summary>
    public bool HasListedInstanceAdmin(IEnumerable<AdminUser> users) =>
        users.Any(user =>
            user is { Enabled: true, EffectiveRole: UserRole.InstanceAdmin } &&
            AdminEmailAllowList.IsAllowed(user.Email, AllowedEmails));

    /// <summary>
    /// True when the change would leave the console with no way in: token login is off (set to
    /// false; automatic mode turns the token back on) and no instance administrator is reachable
    /// after the change.
    /// </summary>
    /// <param name="usersAfter">The users as they will be after the change.</param>
    public bool LocksOut(
        IEnumerable<AdminUser> usersAfter,
        IReadOnlyCollection<string>? allowedEntriesAfter = null,
        bool? allowTokenLoginAfter = null,
        IEnumerable<string>? providerSchemesAfter = null)
    {
        var tokenLogin = allowTokenLoginAfter ?? AllowTokenLogin;
        return tokenLogin == false && !HasReachableInstanceAdmin(usersAfter, allowedEntriesAfter, providerSchemesAfter);
    }
}

/// <summary>
/// One OIDC provider's client registration. The operator creates this in their own Google
/// Cloud or Entra tenant; nothing is shipped with the product.
/// </summary>
public class AdminAuthProviderConfiguration
{
    /// <summary>
    /// OIDC issuer, e.g. <c>https://accounts.google.com</c> or
    /// <c>https://login.microsoftonline.com/common/v2.0</c>. Discovery does the rest.
    /// </summary>
    public string? Authority { get; set; }

    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }

    /// <summary>Human-readable name for the login button. Falls back to the scheme name.</summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// True only when every value needed to complete a redirect flow is present. Partial
    /// configuration is treated as absent so a half-finished setup fails closed rather than
    /// producing an opaque error at the provider.
    /// </summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Authority) &&
        !string.IsNullOrWhiteSpace(ClientId) &&
        !string.IsNullOrWhiteSpace(ClientSecret);
}
