using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Security;
using Microsoft.Extensions.Logging;

namespace Adjutant.Auth;

/// <summary>
/// Provider records (<c>Adjutant:Providers</c>). They share the file and the lock with the
/// accounts, so a check such as "no account refers to this record" and the write that follows
/// it cannot interleave with an account change.
/// </summary>
public sealed partial class AccountConfigurationService
{
    private const string ProvidersProperty = "Providers";

    public async Task<IReadOnlyList<ProviderDefinition>> GetAllProvidersAsync(CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var (root, _) = await ReadConfigAsync(ct);
            return ParseProviders(GetProvidersArray(root, create: false));
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<ProviderDefinition?> GetProviderAsync(string providerId, CancellationToken ct = default)
    {
        var providers = await GetAllProvidersAsync(ct);
        return providers.FirstOrDefault(p => p.Id.Equals(providerId, StringComparison.OrdinalIgnoreCase));
    }

    public async Task AddProviderAsync(ProviderDefinition provider, CancellationToken ct = default)
    {
        var (valid, error) = AccountValidation.ValidateProviderDefinition(provider, requireSecret: true);
        if (!valid)
            throw new ProviderValidationException(error!);

        await _fileLock.WaitAsync(ct);
        try
        {
            var (root, _) = await ReadConfigAsync(ct);
            var providers = GetProvidersArray(root, create: true)!;
            if (FindProviderIndex(providers, provider.Id) >= 0)
                throw new ProviderValidationException($"Provider record '{provider.Id}' already exists.");

            providers.Add(ProviderToNode(Normalize(provider, ProtectSecret(provider.ClientSecret))));
            await WriteConfigAsync(root, ct);

            _logger.LogInformation("Added provider record {ProviderId} ({Type})", provider.Id, ProviderTypes.Normalize(provider.Type));
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<ProviderUpdateResult> UpdateProviderAsync(
        ProviderDefinition provider, string? confirmForOwner = null, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var (root, accounts) = await ReadConfigAsync(ct);
            var providers = GetProvidersArray(root, create: false);
            var index = providers is null ? -1 : FindProviderIndex(providers, provider.Id);
            if (index < 0)
                throw new InvalidOperationException($"Provider record '{provider.Id}' not found.");

            var current = ParseProvider(providers![index]?.AsObject())!;
            if (!ProviderTypes.AreSame(current.Type, provider.Type))
                throw new ProviderValidationException("The type of a provider record cannot change. Create a new record instead.");

            var secret = provider.ClientSecret switch
            {
                null => current.ClientSecret,
                "" => null,
                var value => ProtectSecret(value)
            };
            var updated = Normalize(provider, secret, current.Id, current.OrganizationId);

            var (valid, error) = AccountValidation.ValidateProviderDefinition(updated, requireSecret: true);
            if (!valid)
                throw new ProviderValidationException(error!);

            providers[index] = ProviderToNode(updated);
            var accountsToConfirm = ConfirmForOwner(accounts, current, updated, AdminEmailAllowList.Normalize(confirmForOwner));
            await WriteConfigAsync(root, ct);

            _logger.LogInformation("Updated provider record {ProviderId}", current.Id);
            return new ProviderUpdateResult(
                ProviderFingerprint.Changes(EffectiveProviderConfig.RecordSettings(current), EffectiveProviderConfig.RecordSettings(updated))
                    .Select(change => change.Key).ToList(),
                accountsToConfirm);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<bool> SetProviderEnabledAsync(string providerId, bool enabled, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var (root, _) = await ReadConfigAsync(ct);
            var providers = GetProvidersArray(root, create: false);
            var index = providers is null ? -1 : FindProviderIndex(providers, providerId);
            if (index < 0)
                throw new InvalidOperationException($"Provider record '{providerId}' not found.");

            // Decided on the stored record, not on a page that may be old.
            var node = providers![index]!.AsObject();
            if (ParseProvider(node)!.Enabled == enabled)
                return false;

            SetProperty(node, "Enabled", enabled);
            await WriteConfigAsync(root, ct);

            _logger.LogInformation("Provider record {ProviderId} is now {State}", providerId, enabled ? "enabled" : "disabled");
            return true;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task RemoveProviderAsync(string providerId, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var (root, accounts) = await ReadConfigAsync(ct);
            var providers = GetProvidersArray(root, create: false);
            var index = providers is null ? -1 : FindProviderIndex(providers, providerId);
            if (index < 0)
                throw new InvalidOperationException($"Provider record '{providerId}' not found.");

            var users = ReferencingAccountIds(accounts, providerId);
            if (users.Count > 0)
                throw new ProviderValidationException(
                    $"Provider record '{providerId}' is used by {users.Count} account(s): {string.Join(", ", users)}. " +
                    "Delete those accounts or move them to another record first.");

            providers!.RemoveAt(index);
            await WriteConfigAsync(root, ct);

            _logger.LogInformation("Removed provider record {ProviderId}", providerId);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<IReadOnlyList<string>> GetReferencingAccountIdsAsync(string providerId, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var (_, accounts) = await ReadConfigAsync(ct);
            return ReferencingAccountIds(accounts, providerId);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<ProviderMigrationResult> MigrateInlineProvidersAsync(CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            // A first run has no settings file and no accounts. Do not create the file here:
            // the first save from the console creates it (see #130).
            if (!File.Exists(ConfigurationPaths.GetConfigFilePath()))
                return ProviderMigrationResult.NothingToDo;

            var configPath = GetConfigPath();
            var (root, accounts) = await ReadConfigAsync(ct);

            // The upgrade runs once. Later it would undo an administrator's choices: link an
            // account that the administrator unlinked, link a new inline account, or make a
            // second record next to one that the administrator edited.
            var adjutant = GetAdjutantSection(root);
            if (GetChild(adjutant, ConfigurationPaths.ProviderRecordsMigratedKey) is JsonValue done &&
                done.TryGetValue<bool>(out var migrated) && migrated)
                return ProviderMigrationResult.NothingToDo;

            var existing = ParseProviders(GetProvidersArray(root, create: false)).ToList();
            var plan = PlanMigration(accounts, existing);
            if (plan.Links.Count == 0)
            {
                // Nothing to move: record only the marker, with no backup. A read-only file is
                // left as it is, and the next start checks again.
                if (CanWrite(configPath))
                {
                    SetProperty(adjutant, ConfigurationPaths.ProviderRecordsMigratedKey, true);
                    await WriteConfigAsync(root, ct);
                }
                return ProviderMigrationResult.NothingToDo;
            }

            if (plan.NewProviders.Any(p => p.ClientSecret is not null) && _passwordProtector is null)
            {
                _logger.LogWarning("Skipped the provider record upgrade: no key is available to encrypt client secrets");
                return new ProviderMigrationResult(0, 0, null, SkippedReadOnly: false);
            }

            if (!CanWrite(configPath))
            {
                _logger.LogWarning(
                    "The config file is read-only, so {Count} account(s) were not moved to provider records. " +
                    "They keep working with their own settings.",
                    plan.Links.Count);
                return new ProviderMigrationResult(0, 0, null, SkippedReadOnly: true);
            }

            string backupPath;
            try
            {
                backupPath = WriteBackup(configPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex,
                    "Could not back up the config file, so {Count} account(s) were not moved to provider records. " +
                    "They keep working with their own settings.",
                    plan.Links.Count);
                return new ProviderMigrationResult(0, 0, null, SkippedReadOnly: true);
            }

            var providers = GetProvidersArray(root, create: true)!;
            foreach (var provider in plan.NewProviders)
                providers.Add(ProviderToNode(provider.ClientSecret is null ? provider : Normalize(provider, ProtectSecret(provider.ClientSecret))));

            // The accounts keep their inline settings, so an older version that does not know
            // provider records still works after a downgrade.
            foreach (var (index, providerId) in plan.Links)
            {
                var account = accounts[index]!.AsObject();
                SetProperty(account, "ProviderId", providerId);
                // The record has the account's own settings, so there is nothing for the owner to review.
                if (GetStringProperty(account, "Owner") is not null && FindLinkedProvider(root, account) is { } linked)
                    SetConfirmation(account, linked);
            }
            SetProperty(adjutant, ConfigurationPaths.ProviderRecordsMigratedKey, true);

            await WriteConfigAsync(root, ct);

            _logger.LogInformation(
                "Moved {AccountCount} account(s) to {ProviderCount} new provider record(s). Backup: {BackupPath}",
                plan.Links.Count, plan.NewProviders.Count, backupPath);
            return new ProviderMigrationResult(plan.NewProviders.Count, plan.Links.Count, backupPath, SkippedReadOnly: false);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<int> ConfirmExistingProviderLinksAsync(CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            if (!File.Exists(ConfigurationPaths.GetConfigFilePath()))
                return 0;

            // The upgrade runs once. Later it would accept a change that the owner has not reviewed.
            var (root, accounts) = await ReadConfigAsync(ct);
            var adjutant = GetAdjutantSection(root);
            if (GetChild(adjutant, ConfigurationPaths.ProviderLinksConfirmedKey) is JsonValue done &&
                done.TryGetValue<bool>(out var confirmed) && confirmed)
                return 0;

            var count = 0;
            foreach (var account in accounts.OfType<JsonObject>())
            {
                if (GetStringProperty(account, "Owner") is null || GetChild(account, ConfirmedProviderProperty) is not null ||
                    FindLinkedProvider(root, account) is not { } provider)
                    continue;
                SetConfirmation(account, provider);
                count++;
            }

            if (!CanWrite(GetConfigPath()))
            {
                if (count > 0)
                    _logger.LogWarning(
                        "The config file is read-only, so the provider records of {Count} owned account(s) could not be confirmed. " +
                        "These accounts are inactive. Make the file writable and restart the server.", count);
                return 0;
            }

            SetProperty(adjutant, ConfigurationPaths.ProviderLinksConfirmedKey, true);
            await WriteConfigAsync(root, ct);
            if (count > 0)
                _logger.LogInformation("Confirmed the current provider record of {Count} owned account(s) (one-time upgrade)", count);
            return count;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    // ── Owner confirmation ───────────────────────────────────────────

    private const string ConfirmedProviderProperty = "ConfirmedProvider";

    public async Task ConfirmProviderAsync(string accountId, string expectedFingerprint, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(expectedFingerprint);

        await _fileLock.WaitAsync(ct);
        try
        {
            var (root, accounts) = await ReadConfigAsync(ct);
            var index = FindAccountIndex(accounts, accountId);
            if (index < 0)
                throw new InvalidOperationException($"Account '{accountId}' not found.");

            var node = accounts[index]!.AsObject();
            if (FindLinkedProvider(root, node) is null)
                throw new ProviderValidationException($"Account '{accountId}' has no usable provider record to confirm.");

            ConfirmLink(root, node, expectedFingerprint);
            await WriteConfigAsync(root, ct);
            _logger.LogInformation("The owner of account '{AccountId}' confirmed its provider record", accountId);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    /// <summary>
    /// Confirms the provider record of an owned account when the caller saw the record as it is
    /// now. Without a fingerprint the account stays unconfirmed. Throws when the record changed
    /// after the caller read it, so nobody confirms settings that they did not see.
    /// </summary>
    private static void ConfirmLink(JsonObject root, JsonObject account, string? expectedFingerprint)
    {
        if (expectedFingerprint is null || GetStringProperty(account, "Owner") is null ||
            FindLinkedProvider(root, account) is not { } provider)
            return;

        if (!string.Equals(expectedFingerprint, ProviderFingerprint.Compute(provider), StringComparison.Ordinal))
            throw new ProviderValidationException(
                $"Provider record '{provider.Id}' changed while this page was open. Reload the page and review its settings again.");
        SetConfirmation(account, provider);
    }

    private static void SetConfirmation(JsonObject account, ProviderDefinition provider)
    {
        var confirmed = ProviderFingerprint.Confirm(provider, DateTimeOffset.UtcNow);
        SetProperty(account, ConfirmedProviderProperty, new JsonObject
        {
            ["Fingerprint"] = confirmed.Fingerprint,
            ["Settings"] = DictionaryToNode(confirmed.Settings),
            ["ConfirmedUtc"] = confirmed.ConfirmedUtc!.Value.ToString("O", CultureInfo.InvariantCulture)
        });
    }

    /// <summary>
    /// Confirms a saved record for the accounts of the administrator who saved it, and counts the
    /// accounts that wait for their owners after the save. An account of the administrator that was
    /// already waiting keeps waiting: the form does not show what changed since its last confirmation.
    /// </summary>
    private static int ConfirmForOwner(JsonArray accounts, ProviderDefinition before, ProviderDefinition after, string? owner)
    {
        var oldFingerprint = ProviderFingerprint.Compute(before);
        var newFingerprint = ProviderFingerprint.Compute(after);
        var waiting = 0;
        foreach (var account in accounts.OfType<JsonObject>())
        {
            if (GetStringProperty(account, "Owner") is not { } accountOwner || !IsLinkedTo(account, after))
                continue;

            var confirmed = ParseConfirmedProvider(account)?.Fingerprint;
            if (confirmed == newFingerprint)
                continue;

            if (confirmed == oldFingerprint && owner is not null &&
                string.Equals(accountOwner, owner, StringComparison.OrdinalIgnoreCase))
                SetConfirmation(account, after);
            else
                waiting++;
        }
        return waiting;
    }

    /// <summary>The record that the account names, or null when it is missing, in another organization or of another type.</summary>
    private static ProviderDefinition? FindLinkedProvider(JsonObject root, JsonObject account) =>
        ParseProviders(GetProvidersArray(root, create: false))
            .Where(p => string.Equals(p.Id, GetStringProperty(account, "ProviderId"), StringComparison.OrdinalIgnoreCase))
            .Take(1)
            .FirstOrDefault(p => IsLinkedTo(account, p));

    private static bool IsLinkedTo(JsonObject account, ProviderDefinition provider) =>
        string.Equals(GetStringProperty(account, "ProviderId"), provider.Id, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(GetStringProperty(account, "OrganizationId") ?? AccountInfo.DefaultOrganizationId, provider.OrganizationId, StringComparison.Ordinal) &&
        ProviderTypes.AreSame(GetStringProperty(account, "Provider"), provider.Type);

    private static ConfirmedProvider? ParseConfirmedProvider(JsonObject account)
    {
        if (GetChild(account, ConfirmedProviderProperty) is not JsonObject obj)
            return null;
        return new ConfirmedProvider
        {
            Fingerprint = AsString(GetChild(obj, "Fingerprint")) ?? "",
            Settings = ReadSettings(GetChild(obj, "Settings")),
            ConfirmedUtc = DateTimeOffset.TryParse(AsString(GetChild(obj, "ConfirmedUtc")),
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null
        };
    }

    // ── Account links ────────────────────────────────────────────────

    /// <summary>
    /// Checks the account's link to a provider record before it is written: the record must
    /// exist, fit the account's type, be enabled (unless the account already used it), and allow
    /// every host that the account sets itself.
    /// </summary>
    private static void CheckProviderLink(JsonObject root, AccountInfo account, string? storedProviderId)
    {
        if (string.IsNullOrWhiteSpace(account.ProviderId))
            return;

        var providers = ParseProviders(GetProvidersArray(root, create: false));
        var provider = providers.FirstOrDefault(p => p.Id.Equals(account.ProviderId, StringComparison.OrdinalIgnoreCase));
        var status = EffectiveProviderConfig.CheckLink(account, provider);
        var unchangedLink = string.Equals(storedProviderId, account.ProviderId, StringComparison.OrdinalIgnoreCase);

        switch (status)
        {
            case ProviderLinkStatus.Missing:
                throw new ProviderValidationException($"Provider record '{account.ProviderId}' was not found.");
            case ProviderLinkStatus.TypeMismatch:
                throw new ProviderValidationException(
                    $"Provider record '{account.ProviderId}' is for {provider!.Type} accounts, not {account.Provider}.");
            case ProviderLinkStatus.Disabled when !unchangedLink:
                throw new ProviderValidationException($"Provider record '{account.ProviderId}' is disabled.");
        }

        var rejected = EffectiveProviderConfig.FindDisallowedHosts(account.ProviderConfig, provider!);
        if (rejected.Count > 0)
            throw new ProviderValidationException(
                $"Provider record '{account.ProviderId}' does not allow the host in {string.Join(", ", rejected)}. " +
                "Use a host from the record's allowed hosts, or ask an administrator to add it.");
    }

    private static List<string> ReferencingAccountIds(JsonArray accounts, string providerId)
    {
        var ids = new List<string>();
        foreach (var node in accounts)
        {
            var obj = node as JsonObject;
            if (string.Equals(GetStringProperty(obj, "ProviderId"), providerId, StringComparison.OrdinalIgnoreCase) &&
                GetStringProperty(obj, "Id") is { } id)
                ids.Add(id);
        }
        return ids;
    }

    // ── Migration ────────────────────────────────────────────────────

    private sealed record MigrationPlan(List<ProviderDefinition> NewProviders, List<(int Index, string ProviderId)> Links);

    /// <summary>
    /// Groups the OAuth accounts that have no provider record by organization, type, tenant ID
    /// and client ID (and, for Google, the client secret, so that no account gets a different
    /// secret than it has today). Each group reuses a matching record or gets a new one.
    /// </summary>
    private MigrationPlan PlanMigration(JsonArray accounts, List<ProviderDefinition> existing)
    {
        var newProviders = new List<ProviderDefinition>();
        var links = new List<(int, string)>();
        var groups = new Dictionary<string, string>(StringComparer.Ordinal);
        var usedIds = new HashSet<string>(existing.Select(p => p.Id), StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < accounts.Count; i++)
        {
            var obj = accounts[i] as JsonObject;
            if (obj is null || !string.IsNullOrWhiteSpace(GetStringProperty(obj, "ProviderId")))
                continue;

            var type = ProviderTypes.Normalize(GetStringProperty(obj, "Provider"));
            if (!ProviderTypes.IsOAuth(type) || GetStringProperty(obj, "Id") is null)
                continue;

            var config = ReadSettings(obj["ProviderConfig"] ?? obj["providerConfig"]);
            var clientId = config.GetValueOrDefault("clientId")?.Trim();
            if (string.IsNullOrEmpty(clientId))
                continue;

            var tenantId = config.GetValueOrDefault("tenantId")?.Trim();
            var secret = type == ProviderTypes.Google ? config.GetValueOrDefault("clientSecret") : null;
            if (type == ProviderTypes.Google && string.IsNullOrEmpty(secret))
                continue;

            var organizationId = GetStringProperty(obj, "OrganizationId") ?? AccountInfo.DefaultOrganizationId;
            var key = string.Join('\n', organizationId, type, tenantId?.ToLowerInvariant(), clientId.ToLowerInvariant(), secret);

            if (!groups.TryGetValue(key, out var providerId))
            {
                providerId = existing.FirstOrDefault(p => Matches(p, organizationId, type!, tenantId, clientId, secret))?.Id;
                if (providerId is null)
                {
                    var created = NewMigratedProvider(type!, organizationId, tenantId, clientId, secret, usedIds);
                    newProviders.Add(created);
                    providerId = created.Id;
                }
                groups[key] = providerId;
            }

            links.Add((i, providerId));
        }

        return new MigrationPlan(newProviders, links);
    }

    private bool Matches(ProviderDefinition provider, string organizationId, string type,
        string? tenantId, string clientId, string? secret)
    {
        if (!provider.Enabled ||
            !string.Equals(provider.OrganizationId, organizationId, StringComparison.Ordinal) ||
            ProviderTypes.Normalize(provider.Type) != type ||
            !string.Equals(provider.Settings.GetValueOrDefault("clientId")?.Trim(), clientId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(provider.Settings.GetValueOrDefault("tenantId")?.Trim() ?? "", tenantId ?? "", StringComparison.OrdinalIgnoreCase))
            return false;

        // A record with extra settings (for example scopes) would change how the account signs in.
        if (provider.Settings.Keys.Any(k => !k.Equals("clientId", StringComparison.OrdinalIgnoreCase) &&
                                            !k.Equals("tenantId", StringComparison.OrdinalIgnoreCase)))
            return false;

        if (secret is null)
            return string.IsNullOrEmpty(provider.ClientSecret);

        try
        {
            var stored = provider.ClientSecret is null ? null
                : _passwordProtector is null ? provider.ClientSecret
                : _passwordProtector.Unprotect(provider.ClientSecret);
            return string.Equals(stored, secret, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static ProviderDefinition NewMigratedProvider(string type, string organizationId, string? tenantId,
        string clientId, string? secret, HashSet<string> usedIds)
    {
        var baseId = type switch
        {
            ProviderTypes.Microsoft365 => "microsoft365",
            ProviderTypes.OutlookCom => "outlook-com",
            _ => "google"
        };
        var baseName = type switch
        {
            ProviderTypes.Microsoft365 => "Microsoft 365",
            ProviderTypes.OutlookCom => "Outlook.com",
            _ => "Google"
        };

        var id = baseId;
        for (var n = 2; usedIds.Contains(id); n++)
            id = $"{baseId}-{n}";
        usedIds.Add(id);

        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["clientId"] = clientId };
        if (!string.IsNullOrEmpty(tenantId))
            settings["tenantId"] = tenantId;

        var suffix = id == baseId ? "" : " " + id[(baseId.Length + 1)..];
        return new ProviderDefinition
        {
            Id = id,
            DisplayName = $"{baseName}{suffix} (from existing accounts)",
            Type = type,
            OrganizationId = organizationId,
            Settings = settings,
            ClientSecret = secret
        };
    }

    /// <summary>
    /// True when the file can be opened for writing. A file mounted read-only (for example a
    /// Kubernetes ConfigMap) fails here, before the migration writes a backup.
    /// </summary>
    private static bool CanWrite(string path)
    {
        try
        {
            if (new FileInfo(path).IsReadOnly)
                return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Copies the config file to <c>appsettings.json.bak-yyyyMMddHHmmss</c> next to it.</summary>
    private static string WriteBackup(string path)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var backup = $"{path}.bak-{stamp}";
        for (var n = 2; File.Exists(backup); n++)
            backup = $"{path}.bak-{stamp}-{n}";
        File.Copy(path, backup, overwrite: false);
        return backup;
    }

    // ── JSON helpers ─────────────────────────────────────────────────

    private static JsonArray? GetProvidersArray(JsonObject root, bool create)
    {
        if (GetChild(root, "Adjutant") is not JsonObject adjutant)
            return null;

        if (GetChild(adjutant, ProvidersProperty) is JsonArray providers)
            return providers;
        if (!create)
            return null;

        // No second spelling next to an existing (non-array) value: that would be a duplicate key.
        providers = new JsonArray();
        SetProperty(adjutant, ProvidersProperty, providers);
        return providers;
    }

    private static int FindProviderIndex(JsonArray providers, string providerId)
    {
        for (var i = 0; i < providers.Count; i++)
        {
            if (string.Equals(GetStringProperty(providers[i] as JsonObject, "Id"), providerId, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private static List<ProviderDefinition> ParseProviders(JsonArray? providers)
    {
        var result = new List<ProviderDefinition>();
        if (providers is null)
            return result;

        foreach (var node in providers)
        {
            if (ParseProvider(node as JsonObject) is { } provider)
                result.Add(provider);
        }
        return result;
    }

    private static ProviderDefinition? ParseProvider(JsonObject? obj)
    {
        var id = GetStringProperty(obj, "Id");
        var type = GetStringProperty(obj, "Type");
        if (obj is null || id is null || type is null)
            return null;

        var allowedHosts = (obj["AllowedHosts"] ?? obj["allowedHosts"]) is JsonArray hosts
            ? hosts.Select(AsString).Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h!).ToList()
            : [];

        return new ProviderDefinition
        {
            Id = id,
            DisplayName = GetStringProperty(obj, "DisplayName") ?? id,
            Type = type,
            OrganizationId = GetStringProperty(obj, "OrganizationId") ?? AccountInfo.DefaultOrganizationId,
            Enabled = AsString(obj["Enabled"] ?? obj["enabled"]) is not { } enabled ||
                      !enabled.Equals(bool.FalseString, StringComparison.OrdinalIgnoreCase),
            Settings = ReadSettings(obj["Settings"] ?? obj["settings"]),
            ClientSecret = GetStringProperty(obj, "ClientSecret"),
            AllowedHosts = allowedHosts
        };
    }

    private static JsonObject ProviderToNode(ProviderDefinition provider)
    {
        var obj = new JsonObject
        {
            ["Id"] = provider.Id,
            ["DisplayName"] = provider.DisplayName,
            ["Type"] = provider.Type,
            ["OrganizationId"] = provider.OrganizationId,
            ["Enabled"] = provider.Enabled,
            ["Settings"] = DictionaryToNode(provider.Settings),
            ["AllowedHosts"] = new JsonArray(provider.AllowedHosts.Select(h => JsonValue.Create(h)).ToArray<JsonNode?>())
        };
        if (!string.IsNullOrEmpty(provider.ClientSecret))
            obj["ClientSecret"] = provider.ClientSecret;
        return obj;
    }

    /// <summary>
    /// A clean copy for storage: canonical type, trimmed values, no empty settings, and the
    /// given (already encrypted) secret.
    /// </summary>
    private static ProviderDefinition Normalize(ProviderDefinition provider, string? protectedSecret,
        string? id = null, string? organizationId = null) => new()
    {
        Id = id ?? provider.Id.Trim(),
        DisplayName = provider.DisplayName.Trim(),
        Type = ProviderTypes.Normalize(provider.Type) ?? provider.Type,
        OrganizationId = organizationId ?? provider.OrganizationId,
        Enabled = provider.Enabled,
        Settings = provider.Settings
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .ToDictionary(kv => kv.Key.Trim(), kv => kv.Value.Trim(), StringComparer.OrdinalIgnoreCase),
        ClientSecret = string.IsNullOrEmpty(protectedSecret) ? null : protectedSecret,
        AllowedHosts = provider.AllowedHosts
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList()
    };

    private string? ProtectSecret(string? secret)
    {
        if (string.IsNullOrEmpty(secret) || PasswordProtector.IsProtected(secret))
            return secret;
        if (_passwordProtector is null)
            throw new InvalidOperationException("No key is available to encrypt the client secret.");
        return _passwordProtector.Protect(secret);
    }

    /// <summary>
    /// Reads a settings object as text values, the way the configuration binder reads them:
    /// numbers as their JSON text and booleans as "True" or "False".
    /// </summary>
    private static Dictionary<string, string> ReadSettings(JsonNode? node)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (node is not JsonObject obj)
            return result;

        foreach (var (key, value) in obj)
        {
            if (AsString(value) is { } text)
                result[key] = text;
        }
        return result;
    }

    private static string? AsString(JsonNode? node) => node is JsonValue value
        ? value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>(),
            JsonValueKind.Number => value.ToJsonString(),
            JsonValueKind.True => bool.TrueString,
            JsonValueKind.False => bool.FalseString,
            _ => null
        }
        : null;
}
