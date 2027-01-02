namespace Adjutant.Core.Models;

/// <summary>
/// Represents a configured calendar/email account
/// </summary>
public class AccountInfo
{
    public const string DefaultOrganizationId = "default";

    /// <summary>
    /// Unique identifier for this account (e.g., "work-account", "personal-gmail")
    /// </summary>
    public required string Id { get; init; }

    /// <summary>The owner's sign-in email. Omitted for accounts in the legacy shared scope.</summary>
    public string? Owner { get; init; }

    public string OrganizationId { get; init; } = DefaultOrganizationId;
    
    /// <summary>
    /// Display name for user reference (e.g., "Work Account")
    /// </summary>
    public required string DisplayName { get; init; }
    
    /// <summary>
    /// Provider type: "microsoft365", "google", "outlook.com", "imap", "dav", "ics", "json" (and aliases)
    /// </summary>
    public required string Provider { get; init; }

    /// <summary>
    /// Optional ID of a <see cref="ProviderDefinition"/> in <c>Adjutant:Providers</c>. When set,
    /// the record supplies the provider-level settings and <see cref="ProviderConfig"/> adds only
    /// the account's own values (see <c>EffectiveProviderConfig</c>). When not set, the account
    /// uses its inline <see cref="ProviderConfig"/> as it is.
    /// </summary>
    public string? ProviderId { get; init; }

    /// <summary>
    /// The settings of the provider record that the owner last confirmed. While the record has
    /// other settings, the account is inactive (<see cref="ProviderUnconfirmed"/>). Not used for an
    /// account without an owner. Only the server writes it, never a form or a request.
    /// </summary>
    public ConfirmedProvider? ConfirmedProvider { get; init; }

    /// <summary>
    /// Email domains associated with this account for smart routing (e.g., ["example.com"])
    /// </summary>
    public List<string> Domains { get; init; } = new();
    
    /// <summary>
    /// Whether this account is enabled for queries. The owner sets it. See
    /// <see cref="AccountActivity"/> for every condition that makes an account usable.
    /// </summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// True when an instance administrator disabled the account. Separate from
    /// <see cref="Enabled"/>, so the owner cannot turn it back on: only an instance
    /// administrator can clear it.
    /// </summary>
    public bool AdminDisabled { get; init; }

    /// <summary>The audit ID of the administrator who set <see cref="AdminDisabled"/> (not an email).</summary>
    public string? AdminDisabledBy { get; init; }

    /// <summary>When <see cref="AdminDisabled"/> was set.</summary>
    public DateTimeOffset? AdminDisabledUtc { get; init; }

    /// <summary>
    /// Set by the registry, never read from configuration: the account's provider record is
    /// missing, disabled or does not fit, so the account cannot be used.
    /// </summary>
    public bool ProviderUnavailable { get; internal init; }

    /// <summary>
    /// Set by the registry, never read from configuration: an administrator changed the account's
    /// provider record, and the owner has not confirmed the change.
    /// </summary>
    public bool ProviderUnconfirmed { get; internal init; }

    /// <summary>
    /// Set by the MCP view of the registry, never read from configuration: an administrator
    /// disabled the account's owner.
    /// </summary>
    public bool OwnerDisabled { get; internal init; }

    /// <summary>
    /// Set by the registry, never read from configuration: the host patterns that the account's
    /// provider record allows (its <see cref="ProviderDefinition.AllowedHosts"/> and the hosts
    /// it sets itself). Null for an account without a record. A provider that follows a
    /// redirect checks the new host against these, so a redirect cannot leave the record's policy.
    /// </summary>
    public IReadOnlyList<string>? ProviderHostPatterns { get; internal init; }

    /// <summary>
    /// True when <paramref name="host"/> may be reached for this account: always for an account
    /// without a provider record (the network guard still applies), else only for a host that
    /// matches <see cref="ProviderHostPatterns"/>.
    /// </summary>
    public bool IsHostAllowedByProvider(string? host) =>
        ProviderHostPatterns is null || ProviderDefinition.MatchesAny(host, ProviderHostPatterns);

    /// <summary>
    /// Decides which account a tool uses when the caller names none and several qualify
    /// (higher = preferred; among equals, the first configured one)
    /// </summary>
    public int Priority { get; init; } = 0;
    
    /// <summary>
    /// Which capabilities this account grants to MCP tools. Defaults to everything the
    /// provider supports; turn individual flags off to scope an account down (e.g. read
    /// email but never send, or calendar only).
    /// </summary>
    public AccountPermissions Permissions { get; init; } = new();

    /// <summary>
    /// Provider-specific configuration (tenant ID, client ID, etc.).
    /// Keys are compared case-insensitively so callers can use either camelCase
    /// or PascalCase without coordination.
    /// </summary>
    public Dictionary<string, string> ProviderConfig
    {
        get => _providerConfig;
        init => _providerConfig = NormalizeComparer(value);
    }

    private Dictionary<string, string> _providerConfig = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True when <paramref name="other"/> has the same ID, owner, organization, provider and
    /// provider settings. Providers reuse a cached connection or cached data only for an account
    /// that is the same in this way, so a new account that reuses a removed account's ID never
    /// gets the removed account's state.
    /// </summary>
    public bool HasSameConnection(AccountInfo? other) =>
        other is not null &&
        string.Equals(Id, other.Id, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Owner, other.Owner, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(OrganizationId, other.OrganizationId, StringComparison.Ordinal) &&
        string.Equals(Provider, other.Provider, StringComparison.OrdinalIgnoreCase) &&
        ProviderConfig.Count == other.ProviderConfig.Count &&
        ProviderConfig.All(entry =>
            other.ProviderConfig.TryGetValue(entry.Key, out var value) &&
            string.Equals(entry.Value, value, StringComparison.Ordinal));

    /// <summary>
    /// Returns a copy of this account with another <see cref="ProviderConfig"/> and, when given,
    /// another <see cref="Enabled"/> value. Every other property is copied unchanged.
    /// </summary>
    public AccountInfo WithProviderConfig(Dictionary<string, string> providerConfig, bool? enabled = null) =>
        Copy(providerConfig, enabled ?? Enabled, ProviderUnavailable, ProviderUnconfirmed, OwnerDisabled, ProviderHostPatterns);

    /// <summary>A copy with the runtime flags set. Every other property is copied unchanged.</summary>
    internal AccountInfo WithRuntimeState(
        bool? providerUnavailable = null, bool? ownerDisabled = null, bool? providerUnconfirmed = null) =>
        Copy(ProviderConfig, Enabled, providerUnavailable ?? ProviderUnavailable, providerUnconfirmed ?? ProviderUnconfirmed,
            ownerDisabled ?? OwnerDisabled, ProviderHostPatterns);

    /// <summary>A copy with <see cref="ProviderHostPatterns"/> set. Every other property is copied unchanged.</summary>
    internal AccountInfo WithProviderHostPatterns(IReadOnlyList<string> patterns) =>
        Copy(ProviderConfig, Enabled, ProviderUnavailable, ProviderUnconfirmed, OwnerDisabled, patterns);

    private AccountInfo Copy(Dictionary<string, string> providerConfig, bool enabled, bool providerUnavailable,
        bool providerUnconfirmed, bool ownerDisabled, IReadOnlyList<string>? hostPatterns) => new()
    {
        Id = Id,
        Owner = Owner,
        OrganizationId = OrganizationId,
        DisplayName = DisplayName,
        Provider = Provider,
        ProviderId = ProviderId,
        ConfirmedProvider = ConfirmedProvider,
        Domains = Domains,
        Enabled = enabled,
        AdminDisabled = AdminDisabled,
        AdminDisabledBy = AdminDisabledBy,
        AdminDisabledUtc = AdminDisabledUtc,
        ProviderUnavailable = providerUnavailable,
        ProviderUnconfirmed = providerUnconfirmed,
        OwnerDisabled = ownerDisabled,
        ProviderHostPatterns = hostPatterns,
        Priority = Priority,
        Permissions = Permissions,
        ProviderConfig = providerConfig
    };

    private static Dictionary<string, string> NormalizeComparer(Dictionary<string, string> source) =>
        ReferenceEquals(source.Comparer, StringComparer.OrdinalIgnoreCase)
            ? source
            : new Dictionary<string, string>(source, StringComparer.OrdinalIgnoreCase);
}
