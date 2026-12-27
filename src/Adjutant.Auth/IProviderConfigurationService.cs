using Adjutant.Core.Models;

namespace Adjutant.Auth;

/// <summary>
/// Provides CRUD operations on the provider records (<c>Adjutant:Providers</c>) in the same
/// config file as the accounts. Like <see cref="IAccountConfigurationService"/>, it reads and
/// writes the file directly, so changes are visible on the next read.
/// </summary>
public interface IProviderConfigurationService
{
    /// <summary>Reads all provider records from the config file.</summary>
    Task<IReadOnlyList<ProviderDefinition>> GetAllProvidersAsync(CancellationToken ct = default);

    /// <summary>Reads one provider record by ID, or null when there is none.</summary>
    Task<ProviderDefinition?> GetProviderAsync(string providerId, CancellationToken ct = default);

    /// <summary>
    /// Adds a provider record. A plain-text <see cref="ProviderDefinition.ClientSecret"/> is
    /// encrypted before it is written. Throws <see cref="ProviderValidationException"/> when the
    /// record is not valid, or when a record with the same ID exists.
    /// </summary>
    Task AddProviderAsync(ProviderDefinition provider, CancellationToken ct = default);

    /// <summary>
    /// Updates a provider record. The type cannot change. A null
    /// <see cref="ProviderDefinition.ClientSecret"/> keeps the stored secret; an empty string
    /// removes it; any other value replaces it (encrypted). Throws when the record is not found.
    /// A changed setting makes the owned accounts of the record inactive until their owners confirm it.
    /// </summary>
    /// <param name="confirmForOwner">
    /// The address of the administrator who saves the record. The same write confirms the record
    /// for the accounts that this administrator owns, except those that already waited for a
    /// confirmation. Null (the admin token) confirms nothing.
    /// </param>
    Task<ProviderUpdateResult> UpdateProviderAsync(ProviderDefinition provider, string? confirmForOwner = null, CancellationToken ct = default);

    /// <summary>
    /// Enables or disables a provider record. Returns false when the stored record already had
    /// that state (nothing was written). Throws when the record is not found.
    /// </summary>
    Task<bool> SetProviderEnabledAsync(string providerId, bool enabled, CancellationToken ct = default);

    /// <summary>
    /// Removes a provider record. Throws <see cref="ProviderValidationException"/> while an
    /// account refers to it.
    /// </summary>
    Task RemoveProviderAsync(string providerId, CancellationToken ct = default);

    /// <summary>The IDs of the accounts that refer to the provider record.</summary>
    Task<IReadOnlyList<string>> GetReferencingAccountIdsAsync(string providerId, CancellationToken ct = default);

    /// <summary>
    /// One-time upgrade: creates a provider record for each distinct OAuth app registration
    /// among accounts without a provider record, and points those accounts at it. The accounts
    /// keep their inline settings, so an older version still works. Writes a backup of the file
    /// first. Does nothing when no account needs it, and skips the write (with one warning) when
    /// the file cannot be written.
    /// </summary>
    Task<ProviderMigrationResult> MigrateInlineProvidersAsync(CancellationToken ct = default);

    /// <summary>
    /// One-time upgrade: confirms the current provider record of every owned account, for accounts
    /// from before confirmations existed. It trusts each record as it is at that moment. Returns
    /// the number of accounts confirmed. When the file cannot be written, it logs a warning and the
    /// accounts stay inactive.
    /// </summary>
    Task<int> ConfirmExistingProviderLinksAsync(CancellationToken ct = default);
}

/// <summary>The outcome of <see cref="IProviderConfigurationService.UpdateProviderAsync"/>.</summary>
/// <param name="ChangedSettings">The names of the settings that changed, without their values.</param>
/// <param name="AccountsToConfirm">The number of accounts that wait for their owners after the save, including those that already waited.</param>
public sealed record ProviderUpdateResult(IReadOnlyList<string> ChangedSettings, int AccountsToConfirm);

/// <summary>The outcome of <see cref="IProviderConfigurationService.MigrateInlineProvidersAsync"/>.</summary>
/// <param name="ProvidersCreated">The number of new provider records.</param>
/// <param name="AccountsLinked">The number of accounts that now refer to a provider record.</param>
/// <param name="BackupPath">The backup of the config file, when the migration wrote one.</param>
/// <param name="SkippedReadOnly">True when accounts needed the migration but the file could not be written.</param>
public sealed record ProviderMigrationResult(
    int ProvidersCreated, int AccountsLinked, string? BackupPath, bool SkippedReadOnly)
{
    public static readonly ProviderMigrationResult NothingToDo = new(0, 0, null, false);
}

/// <summary>
/// A provider record, or an account's link to one, breaks a rule (unknown ID, wrong type,
/// disallowed host, record still in use). The message is safe to show to the console user.
/// </summary>
public sealed class ProviderValidationException(string message) : InvalidOperationException(message);
