using Adjutant.Core.Models;
using Adjutant.Core.Providers.Dav;

namespace Adjutant.Core.Providers;

/// <summary>
/// Why an account that refers to a provider record can or cannot be used.
/// </summary>
public enum ProviderLinkStatus
{
    /// <summary>The account has no <see cref="AccountInfo.ProviderId"/>. Its inline config applies.</summary>
    None,

    /// <summary>The record exists, is enabled and matches the account.</summary>
    Ok,

    /// <summary>No record has the ID (or the record is in another organization).</summary>
    Missing,

    /// <summary>The record is disabled.</summary>
    Disabled,

    /// <summary>The record is for another provider type.</summary>
    TypeMismatch,

    /// <summary>The account sets a host that the record does not allow.</summary>
    HostNotAllowed,

    /// <summary>The record's client secret cannot be decrypted (for example, the key ring changed).</summary>
    SecretUnreadable,

    /// <summary>The record changed, and the account's owner has not confirmed the change (see <see cref="ProviderFingerprint"/>).</summary>
    Unconfirmed
}

/// <summary>The result of <see cref="EffectiveProviderConfig.Resolve"/>.</summary>
/// <param name="Account">
/// The account to load. When <see cref="IsUsable"/> is false, it is a disabled copy with an
/// empty <see cref="AccountInfo.ProviderConfig"/> and <see cref="AccountInfo.ProviderUnavailable"/>
/// (or <see cref="AccountInfo.ProviderUnconfirmed"/>) set, so no tool can use it and it holds no secret.
/// </param>
/// <param name="Status">Why the account can or cannot be used.</param>
public sealed record EffectiveAccount(AccountInfo Account, ProviderLinkStatus Status)
{
    public bool IsUsable => Status is ProviderLinkStatus.None or ProviderLinkStatus.Ok;
}

/// <summary>
/// The one place that merges a provider record with an account. The record supplies the
/// provider-level settings. The account adds only its own values: user name, password, folder
/// names, mailbox or collection URL. An account can add a host only when the record does not set
/// it and the host is in the record's <see cref="ProviderDefinition.AllowedHosts"/> (or is a host
/// that the record sets itself). Provider services read the merged dictionary as they read an
/// inline <c>ProviderConfig</c>, so they do not change.
/// </summary>
public static class EffectiveProviderConfig
{
    /// <summary>The key that carries the decrypted client secret in the merged config.</summary>
    public const string ClientSecretKey = "clientSecret";

    private static readonly StringComparer KeyComparer = StringComparer.OrdinalIgnoreCase;

    // Keys that a record may set for each type. Merge ignores every other key, so a record can
    // never replace an account's own values (user name, password, feed URL, file source).
    private static readonly Dictionary<string, HashSet<string>> RecordKeys = new()
    {
        [ProviderTypes.Microsoft365] = Keys("clientId", "tenantId", "scopes"),
        [ProviderTypes.OutlookCom] = Keys("clientId", "tenantId", "scopes"),
        [ProviderTypes.Google] = Keys("clientId", "scopes"),
        [ProviderTypes.Imap] = Keys("imapHost", "imapPort", "smtpHost", "smtpPort"),
        [ProviderTypes.Exchange] = Keys("ewsUrl"),
        [ProviderTypes.Dav] = Keys("preset", "caldavUrl", "carddavUrl"),
        [ProviderTypes.Ics] = Keys(),
        [ProviderTypes.Json] = Keys("clientId", "tenantId")
    };

    // Keys that an account may carry for each type, when the record does not set them.
    private static readonly Dictionary<string, HashSet<string>> AccountKeys = new()
    {
        [ProviderTypes.Microsoft365] = Keys("scopes"),
        [ProviderTypes.OutlookCom] = Keys("scopes"),
        [ProviderTypes.Google] = Keys("scopes"),
        [ProviderTypes.Imap] = Keys("username", "password", "imapPort", "smtpPort",
            "inboxFolder", "sentFolder", "trashFolder", "junkFolder", "draftsFolder"),
        [ProviderTypes.Exchange] = Keys("username", "password"),
        [ProviderTypes.Dav] = Keys("username", "password", "enableCalendar", "enableContacts"),
        [ProviderTypes.Ics] = Keys("cacheTtlMinutes"),
        [ProviderTypes.Json] = Keys("source", "filePath", "contactsFilePath", "emailsFilePath",
            "oneDrivePath", "contactsOneDrivePath", "emailsOneDrivePath", "authAccountId",
            "clientId", "tenantId", "cacheTtlMinutes")
    };

    // Keys that hold a host or a URL. An account may set one only when the host is allowed.
    private static readonly Dictionary<string, HashSet<string>> HostKeys = new()
    {
        [ProviderTypes.Imap] = Keys("imapHost", "smtpHost"),
        [ProviderTypes.Exchange] = Keys("ewsUrl"),
        [ProviderTypes.Dav] = Keys("caldavUrl", "carddavUrl", "calendarHomeSet", "addressbookHomeSet"),
        [ProviderTypes.Ics] = Keys("icsUrl")
    };

    /// <summary>
    /// Builds the account that the registry loads.
    /// </summary>
    /// <param name="account">The account as stored.</param>
    /// <param name="provider">The record that <see cref="AccountInfo.ProviderId"/> names, or null when there is none.</param>
    /// <param name="unprotectSecret">
    /// Decrypts the record's <see cref="ProviderDefinition.ClientSecret"/>. When null, the stored
    /// (encrypted) value goes into the merged config, which is enough to validate a form.
    /// </param>
    public static EffectiveAccount Resolve(
        AccountInfo account, ProviderDefinition? provider, Func<string, string>? unprotectSecret = null)
    {
        if (string.IsNullOrWhiteSpace(account.ProviderId))
            return new EffectiveAccount(account, ProviderLinkStatus.None);

        var status = CheckLink(account, provider);
        if (status != ProviderLinkStatus.Ok)
            return Inactive(account, status);
        if (!ProviderFingerprint.IsConfirmed(account, provider!))
            return Inactive(account, ProviderLinkStatus.Unconfirmed);

        var merged = Merge(account.ProviderConfig, provider!, out var rejectedKeys);
        if (rejectedKeys.Count > 0)
            return Inactive(account, ProviderLinkStatus.HostNotAllowed);

        if (!string.IsNullOrEmpty(provider!.ClientSecret))
        {
            try
            {
                merged[ClientSecretKey] = unprotectSecret is null
                    ? provider.ClientSecret
                    : unprotectSecret(provider.ClientSecret);
            }
            catch (Exception)
            {
                return Inactive(account, ProviderLinkStatus.SecretUnreadable);
            }
        }

        // The hosts the record allows travel with the account, so a provider that follows a
        // redirect (the ICS feed) can hold every hop to the same policy as the configured URL.
        var hostPatterns = provider.AllowedHosts.Concat(ProviderHosts(provider)).ToList();
        return new EffectiveAccount(
            account.WithProviderConfig(merged).WithProviderHostPatterns(hostPatterns), ProviderLinkStatus.Ok);
    }

    /// <summary>
    /// Checks that <paramref name="provider"/> exists, is enabled and fits the account
    /// (same type and organization). Does not check hosts.
    /// </summary>
    public static ProviderLinkStatus CheckLink(AccountInfo account, ProviderDefinition? provider)
    {
        if (string.IsNullOrWhiteSpace(account.ProviderId))
            return ProviderLinkStatus.None;
        if (provider is null ||
            !string.Equals(provider.Id, account.ProviderId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(provider.OrganizationId, account.OrganizationId, StringComparison.Ordinal))
            return ProviderLinkStatus.Missing;
        if (!provider.Enabled)
            return ProviderLinkStatus.Disabled;
        if (!ProviderTypes.AreSame(provider.Type, account.Provider))
            return ProviderLinkStatus.TypeMismatch;
        return ProviderLinkStatus.Ok;
    }

    /// <summary>
    /// The settings that the record supplies to its accounts: the keys that a record of its type
    /// may set, with a value. Every other key in <see cref="ProviderDefinition.Settings"/> has no
    /// effect (see <see cref="IgnoredRecordKeys"/>).
    /// </summary>
    public static Dictionary<string, string> RecordSettings(ProviderDefinition provider)
    {
        var type = ProviderTypes.Normalize(provider.Type) ?? "";
        return provider.Settings
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value) && IsIn(RecordKeys, type, kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value, KeyComparer);
    }

    /// <summary>The keys in the record's settings that a record of its type may not set, so they have no effect.</summary>
    public static IReadOnlyList<string> IgnoredRecordKeys(ProviderDefinition provider)
    {
        var type = ProviderTypes.Normalize(provider.Type) ?? "";
        return provider.Settings
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value) && !IsIn(RecordKeys, type, kv.Key))
            .Select(kv => kv.Key)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Merges the record's settings with the account's own values. Keys that the record sets win.
    /// The record adds only the keys that its type allows (see <see cref="RecordSettings"/>).
    /// The account adds only the keys that its type allows. Keys of the account that the record
    /// does not allow are left out.
    /// </summary>
    /// <param name="rejectedHostKeys">The account's host keys whose host is not allowed.</param>
    public static Dictionary<string, string> Merge(
        IReadOnlyDictionary<string, string> accountConfig, ProviderDefinition provider, out IReadOnlyList<string> rejectedHostKeys)
    {
        var type = ProviderTypes.Normalize(provider.Type) ?? "";
        var merged = RecordSettings(provider);

        if (!string.IsNullOrEmpty(provider.ClientSecret))
            merged[ClientSecretKey] = provider.ClientSecret;

        var rejected = new List<string>();
        var ownHosts = ProviderHosts(provider);
        foreach (var (key, value) in accountConfig)
        {
            if (merged.ContainsKey(key))
                continue;

            if (IsIn(AccountKeys, type, key))
            {
                merged[key] = value;
            }
            else if (IsIn(HostKeys, type, key) && !string.IsNullOrWhiteSpace(value))
            {
                if (IsHostAllowed(value, provider, ownHosts))
                    merged[key] = value;
                else
                    rejected.Add(key);
            }
        }

        // A DAV account may choose its own preset (for example iCloud) when the record sets
        // none. The preset fills in service URLs, so those URLs must pass the record's host rules
        // like any other host that the account sets.
        if (type == ProviderTypes.Dav && !merged.ContainsKey(PresetKey) &&
            accountConfig.FirstOrDefault(kv => KeyComparer.Equals(kv.Key, PresetKey)).Value is { } preset &&
            !string.IsNullOrWhiteSpace(preset))
        {
            var implied = new Dictionary<string, string>(merged, KeyComparer);
            DavHostPolicy.ApplyPreset(preset, implied);
            var allowed = implied
                .Where(kv => !merged.ContainsKey(kv.Key) && IsIn(HostKeys, type, kv.Key))
                .All(kv => IsHostAllowed(kv.Value, provider, ownHosts));
            if (allowed)
                merged[PresetKey] = preset;
            else
                rejected.Add(PresetKey);
        }

        rejectedHostKeys = rejected;
        return merged;
    }

    private const string PresetKey = "preset";

    /// <summary>
    /// The account's host keys (for example <c>imapHost</c> or <c>icsUrl</c>) whose host the
    /// record does not allow. Keys that the record sets itself are not checked, because the
    /// record's value wins. An empty list means the account may be saved with this record.
    /// </summary>
    public static IReadOnlyList<string> FindDisallowedHosts(
        IReadOnlyDictionary<string, string> accountConfig, ProviderDefinition provider)
    {
        Merge(accountConfig, provider, out var rejected);
        return rejected;
    }

    /// <summary>
    /// Keeps only the keys that an account with this record should store: its own values, and
    /// the host keys that the record does not set. Used when the console saves a new account,
    /// so that the account does not repeat (or try to override) the record's settings.
    /// </summary>
    public static Dictionary<string, string> AccountOnly(
        IReadOnlyDictionary<string, string> accountConfig, ProviderDefinition provider)
    {
        var type = ProviderTypes.Normalize(provider.Type) ?? "";
        var result = new Dictionary<string, string>(KeyComparer);
        var recordSettings = RecordSettings(provider);
        foreach (var (key, value) in accountConfig)
        {
            if (recordSettings.ContainsKey(key))
                continue;
            if (IsIn(AccountKeys, type, key) || (IsIn(HostKeys, type, key) && !string.IsNullOrWhiteSpace(value)) ||
                (type == ProviderTypes.Dav && KeyComparer.Equals(key, PresetKey) && !string.IsNullOrWhiteSpace(value)))
                result[key] = value;
        }
        return result;
    }

    /// <summary>True when an account of <paramref name="type"/> may carry <paramref name="key"/> itself.</summary>
    /// <remarks>A DAV <c>preset</c> counts: the account may set it when the record sets none.</remarks>
    public static bool IsAccountKey(string type, string key) =>
        IsIn(AccountKeys, ProviderTypes.Normalize(type) ?? "", key) ||
        IsIn(HostKeys, ProviderTypes.Normalize(type) ?? "", key) ||
        (ProviderTypes.Normalize(type) == ProviderTypes.Dav && KeyComparer.Equals(key, PresetKey));

    /// <summary>True when <paramref name="key"/> holds a host or URL for <paramref name="type"/>.</summary>
    public static bool IsHostKey(string type, string key) =>
        IsIn(HostKeys, ProviderTypes.Normalize(type) ?? "", key);

    /// <summary>
    /// The host part of a setting: the host of an absolute URL, or the value itself when it is
    /// a bare host name. Null when the value has no usable host.
    /// </summary>
    public static string? ExtractHost(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host) &&
            trimmed.Contains("://", StringComparison.Ordinal))
            return uri.IdnHost;

        // A bare host, maybe with a port ("mail.example.com:993").
        var host = trimmed;
        var colon = host.LastIndexOf(':');
        if (colon > 0 && host.IndexOf(':') == colon && int.TryParse(host[(colon + 1)..], out _))
            host = host[..colon];

        return Uri.CheckHostName(host) == UriHostNameType.Unknown ? null : host;
    }

    /// <summary>
    /// The host of a setting in its ASCII (punycode) form, for a person to check. A name with
    /// look-alike letters from another alphabet then does not look like the real one.
    /// </summary>
    public static string? DisplayHost(string? value) =>
        ExtractHost(value) is not { } host ? null
        : Uri.TryCreate("https://" + host, UriKind.Absolute, out var uri) && uri.IdnHost.Length > 0 ? uri.IdnHost
        : host;

    private static bool IsHostAllowed(string value, ProviderDefinition provider, IReadOnlyList<string> ownHosts)
    {
        var host = ExtractHost(value);
        return host is not null &&
               (provider.IsHostAllowed(host) || ProviderDefinition.MatchesAny(host, ownHosts));
    }

    // The hosts that the record itself sets (for example its imapHost or caldavUrl). A DAV
    // preset counts too: the service URLs that the preset implies belong to the record.
    private static List<string> ProviderHosts(ProviderDefinition provider)
    {
        var type = ProviderTypes.Normalize(provider.Type) ?? "";
        var settings = RecordSettings(provider);
        if (type == ProviderTypes.Dav && settings.ContainsKey(PresetKey))
            DavHostPolicy.ApplyPreset(null, settings);

        var hosts = new List<string>();
        foreach (var (key, value) in settings)
        {
            if (IsIn(HostKeys, type, key) && ExtractHost(value) is { } host)
                hosts.Add(host);
        }
        return hosts;
    }

    // Enabled stays false as well, so code that reads only Enabled still refuses the account.
    private static EffectiveAccount Inactive(AccountInfo account, ProviderLinkStatus status) =>
        new(account.WithProviderConfig(new Dictionary<string, string>(KeyComparer), enabled: false)
            .WithRuntimeState(
                providerUnavailable: status != ProviderLinkStatus.Unconfirmed,
                providerUnconfirmed: status == ProviderLinkStatus.Unconfirmed), status);

    private static bool IsIn(Dictionary<string, HashSet<string>> table, string type, string key) =>
        table.TryGetValue(type, out var keys) && keys.Contains(key);

    private static HashSet<string> Keys(params string[] keys) => new(keys, KeyComparer);
}
