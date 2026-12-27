namespace Adjutant.Core.Security;

/// <summary>
/// Tracks the console users: the identities that have signed in, and the role and state of
/// each address on the allow-list.
/// </summary>
public interface IAdminUserStore
{
    /// <summary>All known users, ordered by email.</summary>
    IReadOnlyList<AdminUser> List();

    /// <summary>
    /// True once an OIDC admin sign-in has been recorded through one of <paramref name="providers"/>.
    /// Records are written only after the allow-list check or the claim code has passed, so this
    /// means one of those providers is known to work end to end, which is when the break-glass
    /// token login can safely turn itself off. Pass the currently configured schemes: a sign-in
    /// through a provider that has since been removed proves nothing about the ones left.
    /// </summary>
    bool HasRecordedSignIn(IEnumerable<string> providers);

    /// <summary>Looks up a user by email, or null when the address is unknown.</summary>
    AdminUser? Find(string? email);

    /// <summary>
    /// Records a successful provider authentication and enforces the binding of the subject and
    /// the authority. A <see cref="AdminSignInResult.SubjectMismatch"/> or
    /// <see cref="AdminSignInResult.AuthorityMismatch"/> result means the sign-in must be refused.
    /// </summary>
    /// <param name="authority">The OIDC authority of the provider now. Null when it is not known.</param>
    /// <param name="clientId">The client ID of the provider now. Null when it is not known.</param>
    AdminSignInResult RecordSignIn(string email, string provider, string? subject, string? authority = null, string? clientId = null);

    /// <summary>
    /// Forgets a user, unbinding their subject. Returns false when unknown. The console does not
    /// use this: removal from the allow-list keeps the record, so that nobody can bind their own
    /// identity to the address of a removed user.
    /// </summary>
    bool Remove(string email);

    /// <summary>
    /// The role that the server applies to the address. An unknown address is a
    /// <see cref="UserRole.Member"/>. Does not check <see cref="AdminUser.Enabled"/>.
    /// </summary>
    UserRole GetRole(string? email) => Find(email)?.EffectiveRole ?? UserRole.Member;

    /// <summary>False only when an administrator disabled the address.</summary>
    bool IsEnabled(string? email) => Find(email)?.Enabled ?? true;

    /// <summary>True when the address is an enabled <see cref="UserRole.InstanceAdmin"/>.</summary>
    bool IsInstanceAdmin(string? email) =>
        Find(email) is { Enabled: true, EffectiveRole: UserRole.InstanceAdmin };

    /// <summary>
    /// Sets the role of an address. Writes a record for an address that has not signed in yet,
    /// so a role can be given before the first sign-in.
    /// </summary>
    void SetRole(string email, UserRole role) => throw new NotSupportedException();

    /// <summary>
    /// Enables or disables an address. Writes a record for an address that has not signed in yet.
    /// </summary>
    void SetEnabled(string email, bool enabled) => throw new NotSupportedException();

    /// <summary>
    /// Applies <paramref name="change"/> to the record of <paramref name="email"/> (a new record
    /// when there is none), but only when <paramref name="accept"/> accepts the full lists of
    /// users before and after the change. The check and the write are one step, so a concurrent change
    /// cannot slip between them. Returns false when the change was refused.
    /// </summary>
    bool TryUpdate(string email, Func<AdminUser, AdminUser> change, Func<IReadOnlyList<AdminUser>, IReadOnlyList<AdminUser>, bool> accept) =>
        throw new NotSupportedException();

    /// <summary>
    /// The one-time upgrade to roles. On the first start of a version with roles, every address
    /// on <paramref name="allowedEntries"/>, and every recorded user that the list allows,
    /// becomes <see cref="UserRole.InstanceAdmin"/>, so the upgrade changes nothing for current
    /// users. The store then records that the upgrade ran, so later calls do nothing.
    /// Returns true when this call ran the upgrade.
    /// </summary>
    bool MigrateRoles(IEnumerable<string> allowedEntries) => false;

    /// <summary>
    /// The one-time upgrade to bound authorities, after <see cref="MigrateRoles"/>. Binds each user
    /// who signed in before the authority was kept to the authority that their provider has now, so
    /// a provider that is pointed at another issuer later cannot sign in as them. A record that has
    /// an authority, or whose provider has none now, stays as it is. The store then records that
    /// the upgrade ran, so later calls do nothing. Returns true when this call ran the upgrade.
    /// </summary>
    /// <param name="currentAuthority">The authority of a provider scheme now, or null when it is not configured.</param>
    bool BindAuthorities(Func<string, string?> currentAuthority) => false;
}
