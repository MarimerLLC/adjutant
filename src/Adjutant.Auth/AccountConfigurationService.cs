using System.Text.Json;
using System.Text.Json.Nodes;
using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using Microsoft.Extensions.Logging;

namespace Adjutant.Auth;

/// <summary>
/// Reads and writes account configuration directly to/from the appsettings.json file
/// using System.Text.Json.Nodes for mutable DOM manipulation.
/// Thread-safe via SemaphoreSlim for in-process concurrency. Provider records
/// (<c>Adjutant:Providers</c>) live in the same file and use the same lock; see
/// AccountConfigurationService.Providers.cs.
/// </summary>
public sealed partial class AccountConfigurationService : IAccountConfigurationService, IProviderConfigurationService
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true
    };

    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private readonly ILogger<AccountConfigurationService> _logger;
    private readonly IM365AuthenticationService? _m365Auth;
    private readonly IReadOnlyList<IPendingSignInCanceller> _pendingSignIns;
    private readonly PasswordProtector? _passwordProtector;

    /// <param name="m365Auth">
    /// The server's Microsoft sign-in service. When given, clearing or removing an account's
    /// credentials also drops the tokens that the service holds in memory.
    /// </param>
    /// <param name="pendingSignIns">
    /// The server's running sign-in flows. They are cancelled before an account's credentials are
    /// cleared, so a flow that finishes late cannot store tokens again.
    /// </param>
    /// <param name="passwordProtector">
    /// Encrypts the client secret of provider records. Without it, the service refuses to store a secret.
    /// </param>
    public AccountConfigurationService(
        ILogger<AccountConfigurationService> logger,
        IM365AuthenticationService? m365Auth = null,
        IEnumerable<IPendingSignInCanceller>? pendingSignIns = null,
        PasswordProtector? passwordProtector = null)
    {
        _logger = logger;
        _m365Auth = m365Auth;
        _pendingSignIns = pendingSignIns?.ToList() ?? [];
        _passwordProtector = passwordProtector;
    }

    public async Task<IReadOnlyList<AccountInfo>> GetAllAccountsFromConfigAsync(CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var (_, accountsArray) = await ReadConfigAsync(ct);
            return ParseAccounts(accountsArray);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<AccountInfo?> GetAccountFromConfigAsync(string accountId, CancellationToken ct = default)
    {
        var accounts = await GetAllAccountsFromConfigAsync(ct);
        return accounts.FirstOrDefault(a => a.Id.Equals(accountId, StringComparison.OrdinalIgnoreCase));
    }

    public async Task AddAccountAsync(AccountInfo account, string? expectedProviderFingerprint = null, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var (root, accountsArray) = await ReadConfigAsync(ct);

            // Check for duplicate
            if (FindAccountIndex(accountsArray, account.Id) >= 0)
                throw new InvalidOperationException($"Account '{account.Id}' already exists.");
            if (account.Owner is not null && ConfigurationPaths.HasAccountCredentials(account.Id))
                throw new InvalidOperationException($"Account '{account.Id}' has cached credentials. Choose a new account ID.");
            CheckProviderLink(root, account, storedProviderId: null);

            var node = AccountInfoToNode(account);
            ConfirmLink(root, node, expectedProviderFingerprint);
            accountsArray.Add(node);
            await WriteConfigAsync(root, ct);

            _logger.LogInformation("Added account '{AccountId}' ({Provider})", account.Id, account.Provider);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task UpdateAccountAsync(AccountInfo account, string? expectedProviderFingerprint = null, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var (root, accountsArray) = await ReadConfigAsync(ct);

            var index = FindAccountIndex(accountsArray, account.Id);
            if (index < 0)
                throw new InvalidOperationException($"Account '{account.Id}' not found.");

            // An edit may have started before the operator reassigned the account.
            var current = accountsArray[index]?.AsObject();
            var storedProviderId = GetStringProperty(current, "ProviderId");
            CheckProviderLink(root, account, storedProviderId);
            var updated = AccountInfoToNode(account);
            updated["Owner"] = GetStringProperty(current, "Owner");
            updated["OrganizationId"] = GetStringProperty(current, "OrganizationId") ?? AccountInfo.DefaultOrganizationId;
            // Only SetAdminDisabledAsync changes an administrator's disable, so an edit by the
            // owner can never clear it.
            CopyAdminDisabled(current, updated);
            // The confirmation also comes from the stored entry, never from the caller. An edit that
            // keeps the record must not accept a change that the owner has not reviewed.
            if (!string.Equals(storedProviderId, account.ProviderId, StringComparison.OrdinalIgnoreCase))
                ConfirmLink(root, updated, expectedProviderFingerprint);
            else if (GetChild(current!, ConfirmedProviderProperty) is { } confirmed && !string.IsNullOrWhiteSpace(storedProviderId))
                updated[ConfirmedProviderProperty] = confirmed.DeepClone();
            accountsArray[index] = updated;
            await WriteConfigAsync(root, ct);

            _logger.LogInformation("Updated account '{AccountId}'", account.Id);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task SetAdminDisabledAsync(string accountId, bool disabled, string? actorId, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var (root, accountsArray) = await ReadConfigAsync(ct);
            var index = FindAccountIndex(accountsArray, accountId);
            if (index < 0)
                throw new InvalidOperationException($"Account '{accountId}' not found.");

            var node = accountsArray[index]!.AsObject();
            RemoveProperty(node, "AdminDisabled");
            RemoveProperty(node, "AdminDisabledBy");
            RemoveProperty(node, "AdminDisabledUtc");
            if (disabled)
            {
                node["AdminDisabled"] = true;
                if (actorId is not null)
                    node["AdminDisabledBy"] = actorId;
                node["AdminDisabledUtc"] = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            }

            await WriteConfigAsync(root, ct);
            _logger.LogInformation("Account '{AccountId}' admin-disabled flag set to {Disabled}", accountId, disabled);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task AssignOwnerAsync(string accountId, string owner, CancellationToken ct = default)
    {
        var normalized = AdminEmailAllowList.Normalize(owner)
            ?? throw new ArgumentException("An owner email address is required.", nameof(owner));

        await _fileLock.WaitAsync(ct);
        try
        {
            var (root, accountsArray) = await ReadConfigAsync(ct);
            var index = FindAccountIndex(accountsArray, accountId);
            if (index < 0)
                throw new InvalidOperationException($"Account '{accountId}' not found.");

            var node = accountsArray[index]!.AsObject();
            // An owned account is never given to someone else: its tokens belong to the owner.
            // Use a new account ID for a new owner.
            if (GetStringProperty(node, "Owner") is not null)
                throw new InvalidOperationException($"Account '{accountId}' already has an owner.");

            RemoveProperty(node, "Owner");
            node["Owner"] = normalized;
            if (FindLinkedProvider(root, node) is { } provider)
                SetConfirmation(node, provider);
            await WriteConfigAsync(root, ct);
            _logger.LogInformation("Assigned an owner to account '{AccountId}'", accountId);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task RemoveAccountAsync(string accountId, bool clearCredentials = false, CancellationToken ct = default)
    {
        string? provider = null;
        string? ownedAccountId = null;

        await _fileLock.WaitAsync(ct);
        try
        {
            var (root, accountsArray) = await ReadConfigAsync(ct);

            var index = FindAccountIndex(accountsArray, accountId);
            if (index < 0)
                throw new InvalidOperationException($"Account '{accountId}' not found.");

            // Capture provider before removal for credential clearing
            var node = accountsArray[index]?.AsObject();
            provider = GetStringProperty(node, "Provider");
            if (GetStringProperty(node, "Owner") is not null)
            {
                ownedAccountId = GetStringProperty(node, "Id") ?? accountId;
                clearCredentials = false;
            }

            accountsArray.RemoveAt(index);
            await WriteConfigAsync(root, ct);

            _logger.LogInformation("Removed account '{AccountId}'", accountId);
        }
        finally
        {
            _fileLock.Release();
        }

        // The account is removed first, so a failure here cannot leave it configured. Its leftover
        // credentials still block another owner from reusing the ID (see AddAccountAsync).
        if (ownedAccountId is not null)
            DeleteOwnedAccountCredentials(ownedAccountId);

        if (clearCredentials && provider is not null)
        {
            await ClearCredentialsAsync(accountId, provider, ct);
        }
    }

    public Task ClearCredentialsAsync(string accountId, string provider, CancellationToken ct = default)
    {
        switch (provider.ToLowerInvariant())
        {
            case "microsoft365" or "m365" or "outlook.com" or "outlook" or "hotmail":
                ClearMicrosoftCredentials(accountId);
                break;
            case "google" or "gmail" or "google workspace":
                ClearGoogleCredentials(accountId);
                break;
            default:
                _logger.LogDebug("No credentials to clear for provider '{Provider}'", provider);
                break;
        }
        return Task.CompletedTask;
    }

    public async Task<bool> AccountExistsAsync(string accountId, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var (_, accountsArray) = await ReadConfigAsync(ct);
            return FindAccountIndex(accountsArray, accountId) >= 0;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    // ── Private helpers ──────────────────────────────────────────────

    private static string GetConfigPath()
    {
        ConfigurationPaths.EnsureConfigFileExists();
        return ConfigurationPaths.GetConfigFilePath();
    }

    /// <summary>
    /// Reads the config file and returns the root JsonObject and the Accounts JsonArray.
    /// Creates the Adjutant.Accounts path if it doesn't exist.
    /// </summary>
    private static async Task<(JsonObject Root, JsonArray Accounts)> ReadConfigAsync(CancellationToken ct)
    {
        var configPath = GetConfigPath();
        var json = await File.ReadAllTextAsync(configPath, ct);
        var root = JsonNode.Parse(json)?.AsObject() ?? new JsonObject();

        // Navigate Adjutant → Accounts, creating if missing. The configuration binder matches
        // names case-insensitively, so a hand-edited file may say "adjutant" or "accounts": use
        // that section instead of adding a second one, which would make the file unloadable.
        var adjutant = GetAdjutantSection(root);

        if (GetChild(adjutant, "Accounts") is not JsonArray accounts)
        {
            RemoveProperty(adjutant, "Accounts");
            accounts = new JsonArray();
            adjutant["Accounts"] = accounts;
        }

        return (root, accounts);
    }

    /// <summary>The <c>Adjutant</c> section, whatever the case of its name; created when missing.</summary>
    private static JsonObject GetAdjutantSection(JsonObject root)
    {
        if (GetChild(root, "Adjutant") is JsonObject adjutant)
            return adjutant;

        RemoveProperty(root, "Adjutant");
        adjutant = new JsonObject();
        root["Adjutant"] = adjutant;
        return adjutant;
    }

    /// <summary>The value of a property, matching its name case-insensitively as the configuration binder does.</summary>
    private static JsonNode? GetChild(JsonObject obj, string name)
    {
        if (obj[name] is { } exact)
            return exact;
        foreach (var (key, value) in obj)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                return value;
        }
        return null;
    }

    private static async Task WriteConfigAsync(JsonObject root, CancellationToken ct)
    {
        var configPath = GetConfigPath();
        var json = root.ToJsonString(WriteOptions);
        await File.WriteAllTextAsync(configPath, json, ct);
    }

    /// <summary>
    /// Finds the index of an account in the array by ID (case-insensitive, supports both PascalCase and camelCase).
    /// </summary>
    private static int FindAccountIndex(JsonArray accounts, string accountId)
    {
        for (var i = 0; i < accounts.Count; i++)
        {
            var obj = accounts[i]?.AsObject();
            var id = GetStringProperty(obj, "Id");
            if (id is not null && id.Equals(accountId, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    /// <summary>
    /// Gets a string property from a JsonObject, trying PascalCase first then camelCase.
    /// </summary>
    private static string? GetStringProperty(JsonObject? obj, string pascalName)
    {
        if (obj is null) return null;

        // Try PascalCase
        if (obj[pascalName] is JsonNode pascal)
            return pascal.GetValue<string>();

        // Try camelCase
        var camelName = char.ToLowerInvariant(pascalName[0]) + pascalName[1..];
        if (obj[camelName] is JsonNode camel)
            return camel.GetValue<string>();

        return null;
    }

    /// <summary>
    /// Removes a property in every spelling of its name (PascalCase, camelCase or any other case).
    /// The configuration binder reads names case-insensitively, so two spellings of one name
    /// would be duplicate keys and the file could no longer be loaded.
    /// </summary>
    private static void RemoveProperty(JsonObject node, string name)
    {
        foreach (var key in node.Select(kv => kv.Key)
                     .Where(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase)).ToList())
            node.Remove(key);
    }

    /// <summary>Sets a property, after removing every other spelling of its name.</summary>
    private static void SetProperty(JsonObject node, string name, JsonNode? value)
    {
        RemoveProperty(node, name);
        node[name] = value;
    }

    /// <summary>Copies the administrator's disable from the stored entry to its replacement.</summary>
    private static void CopyAdminDisabled(JsonObject? from, JsonObject to)
    {
        to.Remove("AdminDisabled");
        to.Remove("AdminDisabledBy");
        to.Remove("AdminDisabledUtc");
        if (GetBoolProperty(from, "AdminDisabled") != true)
            return;

        to["AdminDisabled"] = true;
        if (GetStringProperty(from, "AdminDisabledBy") is { } by)
            to["AdminDisabledBy"] = by;
        if (GetStringProperty(from, "AdminDisabledUtc") is { } at)
            to["AdminDisabledUtc"] = at;
    }

    /// <summary>
    /// Converts an AccountInfo to a JsonNode (always PascalCase output).
    /// </summary>
    private static JsonObject AccountInfoToNode(AccountInfo account)
    {
        var obj = new JsonObject
        {
            ["Id"] = account.Id,
            ["Owner"] = account.Owner,
            ["OrganizationId"] = account.OrganizationId,
            ["DisplayName"] = account.DisplayName,
            ["Provider"] = account.Provider,
            ["Enabled"] = account.Enabled,
            ["Priority"] = account.Priority,
            ["Domains"] = new JsonArray(account.Domains.Select(d => JsonValue.Create(d)).ToArray<JsonNode?>()),
            ["Permissions"] = PermissionsToNode(account.Permissions),
            ["ProviderConfig"] = DictionaryToNode(account.ProviderConfig)
        };
        if (!string.IsNullOrWhiteSpace(account.ProviderId))
            obj["ProviderId"] = account.ProviderId;
        if (account.AdminDisabled)
        {
            obj["AdminDisabled"] = true;
            if (account.AdminDisabledBy is not null)
                obj["AdminDisabledBy"] = account.AdminDisabledBy;
            if (account.AdminDisabledUtc is { } at)
                obj["AdminDisabledUtc"] = at.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        }
        return obj;
    }

    private static JsonObject PermissionsToNode(AccountPermissions permissions)
    {
        var obj = new JsonObject();
        foreach (var permission in AccountPermissions.AllPermissions)
            obj[AccountPermissions.ToPropertyName(permission)] = permissions.IsGranted(permission);
        return obj;
    }

    /// <summary>
    /// Reads the optional Permissions block. Any flag the file omits defaults to granted, so
    /// configs written before permissions existed keep every capability they had.
    /// </summary>
    private static AccountPermissions GetPermissionsProperty(JsonObject? obj)
    {
        var node = obj?["Permissions"]?.AsObject() ?? obj?["permissions"]?.AsObject();
        if (node is null)
            return AccountPermissions.All;

        var permissions = AccountPermissions.All;
        foreach (var permission in AccountPermissions.AllPermissions)
        {
            var granted = GetBoolProperty(node, ToPascal(AccountPermissions.ToPropertyName(permission)));
            if (granted is not null)
                permissions = permissions.With(permission, granted.Value);
        }
        return permissions;
    }

    private static string ToPascal(string camelName) =>
        char.ToUpperInvariant(camelName[0]) + camelName[1..];

    private static JsonObject DictionaryToNode(Dictionary<string, string> dict)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in dict)
        {
            obj[key] = value;
        }
        return obj;
    }

    /// <summary>
    /// Parses a JsonArray of accounts into a list of AccountInfo objects.
    /// Handles both PascalCase and camelCase properties.
    /// </summary>
    private static List<AccountInfo> ParseAccounts(JsonArray accountsArray)
    {
        var results = new List<AccountInfo>();

        foreach (var node in accountsArray)
        {
            var obj = node?.AsObject();
            if (obj is null) continue;

            var id = GetStringProperty(obj, "Id");
            var displayName = GetStringProperty(obj, "DisplayName");
            var provider = GetStringProperty(obj, "Provider");

            if (id is null || displayName is null || provider is null)
                continue;

            var enabled = GetBoolProperty(obj, "Enabled") ?? true;
            var priority = GetIntProperty(obj, "Priority") ?? 0;
            var domains = GetStringListProperty(obj, "Domains");
            var permissions = GetPermissionsProperty(obj);
            var providerConfig = GetStringDictProperty(obj, "ProviderConfig");

            results.Add(new AccountInfo
            {
                Id = id,
                Owner = GetStringProperty(obj, "Owner"),
                OrganizationId = GetStringProperty(obj, "OrganizationId") ?? AccountInfo.DefaultOrganizationId,
                DisplayName = displayName,
                Provider = provider,
                ProviderId = GetStringProperty(obj, "ProviderId"),
                ConfirmedProvider = ParseConfirmedProvider(obj),
                Enabled = enabled,
                AdminDisabled = GetBoolProperty(obj, "AdminDisabled") ?? false,
                AdminDisabledBy = GetStringProperty(obj, "AdminDisabledBy"),
                AdminDisabledUtc = DateTimeOffset.TryParse(GetStringProperty(obj, "AdminDisabledUtc"),
                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var disabledAt)
                    ? disabledAt
                    : null,
                Priority = priority,
                Domains = domains,
                Permissions = permissions,
                ProviderConfig = providerConfig
            });
        }

        return results;
    }

    private static bool? GetBoolProperty(JsonObject? obj, string pascalName)
    {
        if (obj is null) return null;
        var camelName = char.ToLowerInvariant(pascalName[0]) + pascalName[1..];
        if (obj[pascalName] is JsonNode p) return p.GetValue<bool>();
        if (obj[camelName] is JsonNode c) return c.GetValue<bool>();
        return null;
    }

    private static int? GetIntProperty(JsonObject? obj, string pascalName)
    {
        if (obj is null) return null;
        var camelName = char.ToLowerInvariant(pascalName[0]) + pascalName[1..];
        if (obj[pascalName] is JsonNode p) return p.GetValue<int>();
        if (obj[camelName] is JsonNode c) return c.GetValue<int>();
        return null;
    }

    private static List<string> GetStringListProperty(JsonObject? obj, string pascalName)
    {
        if (obj is null) return [];
        var camelName = char.ToLowerInvariant(pascalName[0]) + pascalName[1..];
        var arr = obj[pascalName]?.AsArray() ?? obj[camelName]?.AsArray();
        if (arr is null) return [];
        return arr.Select(n => n?.GetValue<string>()).Where(s => s is not null).ToList()!;
    }

    private static Dictionary<string, string> GetStringDictProperty(JsonObject? obj, string pascalName)
    {
        if (obj is null) return [];
        var camelName = char.ToLowerInvariant(pascalName[0]) + pascalName[1..];
        var dictObj = obj[pascalName]?.AsObject() ?? obj[camelName]?.AsObject();
        if (dictObj is null) return [];

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in dictObj)
        {
            if (prop.Value is not null)
                result[prop.Key] = prop.Value.GetValue<string>();
        }
        return result;
    }

    /// <summary>
    /// Stops everything that could still write tokens for the account: running sign-ins first,
    /// then the in-memory MSAL client (which also stops it writing its cache).
    /// </summary>
    private void StopTokenWriters(string accountId)
    {
        foreach (var pending in _pendingSignIns)
            pending.CancelPendingSignIns(accountId);
        _m365Auth?.ForgetAccount(accountId);
    }

    private void DeleteOwnedAccountCredentials(string accountId)
    {
        try
        {
            StopTokenWriters(accountId);
            ConfigurationPaths.DeleteAccountCredentialFiles(accountId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Removed account '{AccountId}' but could not delete its stored credentials. Another owner cannot reuse the ID until they are deleted.",
                accountId);
        }
    }

    private void ClearMicrosoftCredentials(string accountId)
    {
        try
        {
            // Stop sign-ins and the in-memory client first, so nothing writes tokens after the delete.
            StopTokenWriters(accountId);
            // Also clears the macOS Keychain entry, where MSAL keeps the tokens on that platform.
            ConfigurationPaths.DeleteMsalTokenCache(accountId);
            _logger.LogInformation("Cleared MSAL token cache for account '{AccountId}'", accountId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete MSAL token cache for account '{AccountId}'", accountId);
        }
    }

    private void ClearGoogleCredentials(string accountId)
    {
        // A Google consent that finishes after this point must not store tokens again.
        foreach (var pending in _pendingSignIns)
            pending.CancelPendingSignIns(accountId);

        var credDir = ConfigurationPaths.GetGoogleCredentialsDirectory(accountId);
        if (Directory.Exists(credDir))
        {
            try
            {
                Directory.Delete(credDir, recursive: true);
                _logger.LogInformation("Deleted Google credentials for account '{AccountId}'", accountId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete Google credentials for account '{AccountId}'", accountId);
            }
        }
    }
}
