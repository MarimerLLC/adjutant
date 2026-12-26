using Adjutant.Core.Models;

namespace Adjutant.Auth;

/// <summary>
/// Provides CRUD operations on the account configuration file (appsettings.json).
/// This service reads/writes the config file directly — it does NOT use the in-memory
/// IOptionsMonitor pipeline, so changes are visible immediately on the next read.
/// </summary>
public interface IAccountConfigurationService
{
    /// <summary>
    /// Reads all accounts from the config file on disk (fresh read every call).
    /// </summary>
    Task<IReadOnlyList<AccountInfo>> GetAllAccountsFromConfigAsync(CancellationToken ct = default);

    /// <summary>
    /// Reads a single account by ID from the config file on disk.
    /// Returns null if not found.
    /// </summary>
    Task<AccountInfo?> GetAccountFromConfigAsync(string accountId, CancellationToken ct = default);

    /// <summary>
    /// Adds a new account to the config file. Throws if an account with the same ID already exists.
    /// </summary>
    /// <param name="expectedProviderFingerprint">
    /// The fingerprint of the provider record as the owner saw it (see <c>ProviderFingerprint</c>).
    /// It confirms the record for an owned account. Throws <see cref="ProviderValidationException"/>
    /// when the record has changed since. Without it, the account stays inactive until its owner
    /// calls <see cref="ConfirmProviderAsync"/>.
    /// </param>
    Task AddAccountAsync(AccountInfo account, string? expectedProviderFingerprint = null, CancellationToken ct = default);

    /// <summary>
    /// Updates an existing account in the config file. Throws if not found.
    /// </summary>
    /// <param name="expectedProviderFingerprint">
    /// As for <see cref="AddAccountAsync"/>, when the update links the account to another provider
    /// record. An update that keeps the record also keeps the stored confirmation and ignores this
    /// value: an unrelated edit must not accept a change that the owner has not reviewed.
    /// </param>
    Task UpdateAccountAsync(AccountInfo account, string? expectedProviderFingerprint = null, CancellationToken ct = default);

    /// <summary>
    /// Records that the account's owner accepts the provider record as it is now, so the account
    /// becomes active again. The caller must check that the actor owns the account. Throws
    /// <see cref="ProviderValidationException"/> when the record no longer has
    /// <paramref name="expectedFingerprint"/>, the one that the owner reviewed.
    /// </summary>
    Task ConfirmProviderAsync(string accountId, string expectedFingerprint, CancellationToken ct = default);

    /// <summary>
    /// Sets or clears the instance administrator's disable (<see cref="AccountInfo.AdminDisabled"/>).
    /// <paramref name="actorId"/> is the audit ID of the administrator, never an email address.
    /// Throws if not found.
    /// </summary>
    Task SetAdminDisabledAsync(string accountId, bool disabled, string? actorId, CancellationToken ct = default);

    /// <summary>
    /// Gives an account in the legacy shared scope (no owner) to <paramref name="owner"/>.
    /// Throws if not found, or when the account already has an owner: an owned account is never
    /// given to another user. The account's provider record counts as confirmed as it is now: an
    /// administrator controlled the account until this moment.
    /// </summary>
    Task AssignOwnerAsync(string accountId, string owner, CancellationToken ct = default);

    /// <summary>
    /// Removes an account from the config file. Optionally clears cached credentials.
    /// Throws if not found.
    /// </summary>
    Task RemoveAccountAsync(string accountId, bool clearCredentials = false, CancellationToken ct = default);

    /// <summary>
    /// Clears cached credentials (MSAL cache, Google tokens) for the given account
    /// without removing it from the config file.
    /// </summary>
    Task ClearCredentialsAsync(string accountId, string provider, CancellationToken ct = default);

    /// <summary>
    /// Checks whether an account with the given ID exists in the config file.
    /// </summary>
    Task<bool> AccountExistsAsync(string accountId, CancellationToken ct = default);
}
