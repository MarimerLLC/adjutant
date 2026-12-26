using System.Text.RegularExpressions;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;

namespace Adjutant.Auth;

/// <summary>
/// Static validation helpers for account configuration data.
/// </summary>
public static partial class AccountValidation
{
    // ── Auth requirement helpers ─────────────────────────────────────

    /// <summary>
    /// Determines whether an account requires its own authentication credentials.
    /// ICS never needs auth. JSON with local source doesn't need auth.
    /// JSON with onedrive source that delegates via authAccountId doesn't need its own auth.
    /// </summary>
    public static bool RequiresAuthentication(AccountInfo account)
    {
        var provider = account.Provider.ToLowerInvariant();
        return provider switch
        {
            "ics" => false,
            "json" => RequiresJsonAuthentication(account.ProviderConfig),
            _ => true // microsoft365, outlook.com, google
        };
    }

    /// <summary>
    /// For JSON accounts that delegate auth to another account (via authAccountId),
    /// returns that account ID. Returns null for all other cases.
    /// </summary>
    public static string? GetAuthDelegateAccountId(AccountInfo account) =>
        Adjutant.Core.Services.CredentialDelegation.GetLenderId(account);

    private static bool RequiresJsonAuthentication(Dictionary<string, string> config)
    {
        var source = GetConfigValueCaseInsensitive(config, "source");

        // Local file: no auth
        if (source.Equals("local", StringComparison.OrdinalIgnoreCase))
            return false;

        // OneDrive with delegated auth: this account doesn't need its own auth
        var authAccountId = GetConfigValueCaseInsensitive(config, "authAccountId");
        if (!string.IsNullOrWhiteSpace(authAccountId))
            return false;

        // OneDrive with own credentials: needs MSAL auth
        return true;
    }

    private static string GetConfigValueCaseInsensitive(Dictionary<string, string> config, string key)
    {
        var match = config.FirstOrDefault(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        return match.Value ?? "";
    }

    // ── Validation helpers ───────────────────────────────────────────

    /// <summary>Known provider types.</summary>
    public static readonly IReadOnlySet<string> KnownProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "microsoft365", "outlook.com", "google", "ics", "json", "imap", "dav", "caldav", "carddav",
        "exchange", "ews", "exchange-ews", "on-prem-exchange"
    };

    /// <summary>
    /// Validates that the account ID is non-empty, contains no whitespace,
    /// and uses only slug-friendly characters (a-z, 0-9, hyphens, underscores).
    /// </summary>
    public static (bool IsValid, string? Error) ValidateAccountId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return (false, "Account ID is required.");

        if (!SlugRegex().IsMatch(id))
            return (false, "Account ID must contain only lowercase letters, digits, hyphens, and underscores.");

        return (true, null);
    }

    /// <summary>
    /// Validates that the provider string is a known provider type.
    /// </summary>
    public static (bool IsValid, string? Error) ValidateProvider(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider))
            return (false, "Provider is required.");

        if (!KnownProviders.Contains(provider))
            return (false, $"Unknown provider '{provider}'. Known providers: {string.Join(", ", KnownProviders)}.");

        return (true, null);
    }

    /// <summary>
    /// Validates provider-specific required fields in ProviderConfig.
    /// </summary>
    public static (bool IsValid, string? Error) ValidateProviderConfig(string provider, Dictionary<string, string>? config)
    {
        config ??= [];

        return provider.ToLowerInvariant() switch
        {
            "microsoft365" or "outlook.com" => ValidateMicrosoftConfig(config),
            "google" => ValidateRequiredKeys(config, "ClientId", "ClientSecret"),
            "ics" => ValidateIcsConfig(config),
            "json" => ValidateJsonConfig(config),
            "imap" => ValidateRequiredKeys(config, "imapHost", "smtpHost", "username", "password"),
            "exchange" or "ews" or "exchange-ews" or "on-prem-exchange" => ValidateExchangeConfig(config),
            "dav" or "caldav" or "carddav" => ValidateDavConfig(config),
            _ => (false, $"Unknown provider '{provider}'.")
        };
    }

    private static (bool, string?) ValidateMicrosoftConfig(Dictionary<string, string> config)
    {
        var required = ValidateRequiredKeys(config, "TenantId", "ClientId");
        return required.Item1 ? ValidateTenantId(config) : required;
    }

    /// <summary>The tenant ID goes into the sign-in URL, so its form is checked when it is set.</summary>
    private static (bool, string?) ValidateTenantId(Dictionary<string, string> config)
    {
        var tenantId = GetConfigValueCaseInsensitive(config, "tenantId");
        return string.IsNullOrWhiteSpace(tenantId) || MicrosoftTenantId.IsValid(tenantId)
            ? (true, null)
            : (false, MicrosoftTenantId.Rule);
    }

    private static (bool, string?) ValidateExchangeConfig(Dictionary<string, string> config)
    {
        var required = ValidateRequiredKeys(config, "ewsUrl", "username", "password");
        if (!required.Item1)
            return required;

        var url = config.First(kv => kv.Key.Equals("ewsUrl", StringComparison.OrdinalIgnoreCase)).Value;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return (false, "ewsUrl must be a valid HTTPS URL ending in /EWS/Exchange.asmx.");

        return (true, null);
    }

    private static (bool, string?) ValidateDavConfig(Dictionary<string, string> config)
    {
        var usernameOk = config.Any(kv =>
            kv.Key.Equals("username", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value));
        var passwordOk = config.Any(kv =>
            kv.Key.Equals("password", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value));
        if (!usernameOk)
            return (false, "ProviderConfig is missing required key 'username'.");
        if (!passwordOk)
            return (false, "ProviderConfig is missing required key 'password'.");

        var working = new Dictionary<string, string>(config, StringComparer.OrdinalIgnoreCase);
        Adjutant.Core.Providers.Dav.DavHostPolicy.ApplyPreset(
            working.GetValueOrDefault("preset"), working);

        var hasCal = working.Any(kv =>
            kv.Key.Equals("caldavUrl", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value));
        var hasCard = working.Any(kv =>
            kv.Key.Equals("carddavUrl", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value));

        if (!hasCal && !hasCard)
            return (false, "ProviderConfig needs caldavUrl and/or carddavUrl (or an iCloud/Fastmail preset).");

        if (hasCal)
        {
            var url = working.First(kv => kv.Key.Equals("caldavUrl", StringComparison.OrdinalIgnoreCase)).Value;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https")
                return (false, "caldavUrl must be a valid HTTPS URL.");
        }

        if (hasCard)
        {
            var url = working.First(kv => kv.Key.Equals("carddavUrl", StringComparison.OrdinalIgnoreCase)).Value;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https")
                return (false, "carddavUrl must be a valid HTTPS URL.");
        }

        return (true, null);
    }

    private static (bool, string?) ValidateRequiredKeys(Dictionary<string, string> config, params string[] keys)
    {
        foreach (var key in keys)
        {
            // Case-insensitive lookup
            if (!config.Any(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value)))
                return (false, $"ProviderConfig is missing required key '{key}'.");
        }
        return (true, null);
    }

    private static (bool, string?) ValidateIcsConfig(Dictionary<string, string> config)
    {
        var icsUrl = config.FirstOrDefault(kv => kv.Key.Equals("IcsUrl", StringComparison.OrdinalIgnoreCase)).Value;
        if (string.IsNullOrWhiteSpace(icsUrl))
            return (false, "ProviderConfig is missing required key 'IcsUrl'.");

        if (!Uri.TryCreate(icsUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            return (false, "IcsUrl must be a valid HTTP or HTTPS URL.");

        return (true, null);
    }

    private static (bool, string?) ValidateJsonConfig(Dictionary<string, string> config)
    {
        var source = config.FirstOrDefault(kv => kv.Key.Equals("source", StringComparison.OrdinalIgnoreCase)).Value;
        if (string.IsNullOrWhiteSpace(source))
            return (false, "ProviderConfig is missing required key 'source' (local or onedrive).");

        if (!source.Equals("local", StringComparison.OrdinalIgnoreCase) &&
            !source.Equals("onedrive", StringComparison.OrdinalIgnoreCase))
            return (false, "ProviderConfig 'source' must be 'local' or 'onedrive'.");

        if (source.Equals("local", StringComparison.OrdinalIgnoreCase))
        {
            if (!config.Any(kv => kv.Key.Equals("filePath", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value)))
                return (false, "ProviderConfig is missing required key 'filePath' for local source.");
        }
        else
        {
            if (!config.Any(kv => kv.Key.Equals("oneDrivePath", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value)))
                return (false, "ProviderConfig is missing required key 'oneDrivePath' for onedrive source.");
        }

        return ValidateTenantId(config);
    }

    // ── Provider records ─────────────────────────────────────────────

    /// <summary>
    /// Validates an account that may refer to a provider record. Without
    /// <see cref="AccountInfo.ProviderId"/>, this is <see cref="ValidateProviderConfig"/> on the
    /// inline config. With it, the record must exist, be enabled and fit the account's type,
    /// every host that the account sets must be allowed, and the merged config must be complete.
    /// </summary>
    /// <param name="provider">The record that the account names, or null when it was not found.</param>
    /// <param name="allowDisabled">True when the account already used this record, so a disabled record does not block an edit.</param>
    public static (bool IsValid, string? Error) ValidateAccountWithProvider(
        AccountInfo account, ProviderDefinition? provider, bool allowDisabled = false)
    {
        if (string.IsNullOrWhiteSpace(account.ProviderId))
            return ValidateProviderConfig(account.Provider, account.ProviderConfig);

        switch (EffectiveProviderConfig.CheckLink(account, provider))
        {
            case ProviderLinkStatus.Missing:
                return (false, $"Provider record '{account.ProviderId}' was not found.");
            case ProviderLinkStatus.TypeMismatch:
                return (false, $"Provider record '{account.ProviderId}' is for {provider!.Type} accounts, not {account.Provider}.");
            case ProviderLinkStatus.Disabled when !allowDisabled:
                return (false, $"Provider record '{account.ProviderId}' is disabled.");
        }

        var merged = EffectiveProviderConfig.Merge(account.ProviderConfig, provider!, out var rejected);
        if (rejected.Count > 0)
            return (false,
                $"Provider record '{account.ProviderId}' does not allow the host in {string.Join(", ", rejected)}. " +
                "Use a host from the record's allowed hosts, or ask an administrator to add it.");

        return ValidateProviderConfig(account.Provider, merged);
    }

    /// <summary>Validates a provider record ID. Same rules as an account ID.</summary>
    public static (bool IsValid, string? Error) ValidateProviderId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return (false, "Provider record ID is required.");
        if (!SlugRegex().IsMatch(id))
            return (false, "Provider record ID must contain only lowercase letters, digits, hyphens, and underscores.");
        return (true, null);
    }

    /// <summary>
    /// Validates a provider record: ID, name, type, the settings that the type needs, and the
    /// allowed hosts.
    /// </summary>
    /// <param name="requireSecret">True when a Google record must carry a client secret.</param>
    public static (bool IsValid, string? Error) ValidateProviderDefinition(ProviderDefinition provider, bool requireSecret = true)
    {
        var (idValid, idError) = ValidateProviderId(provider.Id);
        if (!idValid)
            return (false, idError);
        if (string.IsNullOrWhiteSpace(provider.DisplayName))
            return (false, "Display name is required.");

        var type = ProviderTypes.Normalize(provider.Type);
        if (type is null)
            return (false, $"Unknown provider type '{provider.Type}'. Known types: {string.Join(", ", ProviderTypes.All)}.");

        string? Setting(string key) =>
            provider.Settings.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

        switch (type)
        {
            case ProviderTypes.Microsoft365 or ProviderTypes.OutlookCom:
                if (Setting("clientId") is null) return (false, "Client ID is required.");
                if (Setting("tenantId") is null) return (false, "Tenant ID is required.");
                break;
            case ProviderTypes.Google:
                if (Setting("clientId") is null) return (false, "Client ID is required.");
                if (requireSecret && string.IsNullOrEmpty(provider.ClientSecret)) return (false, "Client secret is required.");
                break;
        }

        if (!string.IsNullOrEmpty(provider.ClientSecret) && !ProviderTypes.IsOAuth(type))
            return (false, "Only Microsoft and Google provider records have a client secret.");

        if (Setting("tenantId") is { } tenantId && !MicrosoftTenantId.IsValid(tenantId))
            return (false, MicrosoftTenantId.Rule);

        // Only the settings that take effect: a key that a record of this type cannot set is ignored.
        foreach (var (key, value) in EffectiveProviderConfig.RecordSettings(provider))
        {
            if (!EffectiveProviderConfig.IsHostKey(type, key))
                continue;
            if (EffectiveProviderConfig.ExtractHost(value) is null)
                return (false, $"Setting '{key}' does not contain a valid host.");
            if (key.EndsWith("Url", StringComparison.OrdinalIgnoreCase) &&
                (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps))
                return (false, $"Setting '{key}' must be an HTTPS URL.");
        }

        if (provider.AllowedHosts.Count > 0 && !ProviderTypes.IsCredentialOnly(type))
            return (false, "Allowed hosts apply only to IMAP, Exchange, CalDAV/CardDAV and ICS provider records.");
        foreach (var host in provider.AllowedHosts)
        {
            if (ProviderDefinition.ValidateHostPattern(host) is { } error)
                return (false, error);
        }

        return (true, null);
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9\-_]*$")]
    private static partial Regex SlugRegex();
}
