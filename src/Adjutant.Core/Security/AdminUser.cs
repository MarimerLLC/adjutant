using System.Text.Json.Serialization;
using Adjutant.Core.Models;

namespace Adjutant.Core.Security;

/// <summary>
/// A console user: an address on the sign-in allow-list, with its role and state. A record is
/// written at the first sign-in, or before it when an administrator sets the role or disables
/// the address. It also keeps the identity provider, authority and subject that the first
/// sign-in bound. Removal from the allow-list keeps the record (as a member), so the binding
/// stays: an address that is added again must sign in as the same person.
/// </summary>
public sealed record AdminUser
{
    /// <summary>Normalized (lower-cased) email address, as verified by the provider.</summary>
    public required string Email { get; init; }

    /// <summary>
    /// Scheme name of the provider that vouched for the address, e.g. "google". Empty until the
    /// address signs in for the first time. It is never null in the file: builds from before
    /// roles require the property, so an empty value keeps a downgrade working.
    /// </summary>
    public string Provider { get; init; } = "";

    /// <summary>
    /// The provider's stable subject identifier. Bound on first sign-in, then required to match
    /// on later sign-ins, which closes the gap left by an email-only allow-list: an address that
    /// is later reassigned to a different person no longer inherits console access.
    /// </summary>
    public string? Subject { get; init; }

    /// <summary>
    /// The OIDC authority (issuer) of the provider that bound <see cref="Subject"/>. A subject is
    /// unique only at one authority, so later sign-ins must come from the same authority. When an
    /// administrator points the provider at a different authority, the subject check alone does
    /// not stop the new authority from asserting any subject. Records from before this check got
    /// the authority of their provider in a one-time upgrade
    /// (<see cref="IAdminUserStore.BindAuthorities"/>). It is null when that provider was not
    /// configured then, or when someone removed the value on the host; the next sign-in then
    /// binds the current authority.
    /// </summary>
    public string? Authority { get; init; }

    /// <summary>
    /// The client ID of the provider at the last sign-in. Microsoft gives a user a different
    /// subject for each client ID, so after a change of the client ID the bound
    /// <see cref="Subject"/> no longer matches. This value shows that; it is not itself checked at
    /// sign-in. Null in records from before it was kept, until the next sign-in.
    /// </summary>
    public string? ClientId { get; init; }

    /// <summary>The console role. Records from before roles existed read as <see cref="UserRole.Member"/>
    /// until the one-time upgrade (<see cref="IAdminUserStore.MigrateRoles"/>) runs.</summary>
    public UserRole Role { get; init; } = UserRole.Member;

    public string OrganizationId { get; init; } = AccountInfo.DefaultOrganizationId;

    /// <summary>
    /// False when an administrator disabled the user. A disabled user cannot sign in to the
    /// console, and the user's MCP API keys and OAuth tokens stop working.
    /// </summary>
    public bool Enabled { get; init; } = true;

    /// <summary>True once the address has signed in at least once.</summary>
    [JsonIgnore]
    public bool HasSignedIn => !string.IsNullOrEmpty(Provider);

    public DateTimeOffset FirstSeenUtc { get; init; }

    public DateTimeOffset LastSeenUtc { get; init; }

    /// <summary>The role that the server applies. <see cref="UserRole.OrganizationAdmin"/> is not in use yet.</summary>
    [JsonIgnore]
    public UserRole EffectiveRole => Role == UserRole.InstanceAdmin ? UserRole.InstanceAdmin : UserRole.Member;
}
