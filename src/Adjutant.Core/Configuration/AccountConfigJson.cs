using System.Text.Json;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;

namespace Adjutant.Core.Configuration;

/// <summary>
/// Reads account entries from the raw JSON of appsettings.json, for the CLI and the console. Values are read
/// the way the server's configuration binder reads them, so a hand-edited number or boolean
/// (<c>"imapPort": 993</c>, <c>"useSsl": true</c>) never makes one account break a command about another.
/// </summary>
public static class AccountConfigJson
{
    /// <summary>
    /// A setting as text: strings as written, numbers as their JSON text, booleans as "True" or "False"
    /// (as the configuration binder stores them). Null for null, objects and arrays.
    /// </summary>
    public static string? AsString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => bool.TrueString,
        JsonValueKind.False => bool.FalseString,
        _ => null
    };

    /// <summary>
    /// A ProviderConfig object as a case-insensitive map. Entries with an object, array or null
    /// value are left out.
    /// </summary>
    public static Dictionary<string, string> ReadProviderConfig(JsonElement config)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (config.ValueKind != JsonValueKind.Object)
            return result;

        foreach (var property in config.EnumerateObject())
        {
            if (AsString(property.Value) is { } value)
                result[property.Name] = value;
        }
        return result;
    }

    /// <summary>Reads the first of the given property names that the entry has, as text.</summary>
    public static string? ReadString(IReadOnlyDictionary<string, JsonElement> account, params string[] names)
    {
        foreach (var name in names)
        {
            if (account.TryGetValue(name, out var value))
                return AsString(value);
        }
        return null;
    }

    /// <summary>Reads one entry of the Accounts array (PascalCase or camelCase property names).</summary>
    public static AccountInfo ReadAccount(IReadOnlyDictionary<string, JsonElement> account)
    {
        var providerConfig = account.TryGetValue("ProviderConfig", out var config) || account.TryGetValue("providerConfig", out config)
            ? ReadProviderConfig(config)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var enabled = !bool.TryParse(ReadString(account, "Enabled", "enabled"), out var on) || on;
        // As the binder reads it: only "true" (in any case) sets the flag.
        var adminDisabled = bool.TryParse(ReadString(account, "AdminDisabled", "adminDisabled"), out var disabled) && disabled;

        return new AccountInfo
        {
            Id = ReadString(account, "Id", "id") ?? "",
            DisplayName = ReadString(account, "DisplayName", "displayName") ?? "",
            Provider = ReadString(account, "Provider", "provider") ?? "",
            ProviderId = ReadString(account, "ProviderId", "providerId"),
            ConfirmedProvider = ReadConfirmedProvider(account),
            Owner = ReadString(account, "Owner", "owner"),
            OrganizationId = ReadString(account, "OrganizationId", "organizationId") ?? AccountInfo.DefaultOrganizationId,
            Enabled = enabled,
            AdminDisabled = adminDisabled,
            AdminDisabledBy = ReadString(account, "AdminDisabledBy", "adminDisabledBy"),
            AdminDisabledUtc = DateTimeOffset.TryParse(ReadString(account, "AdminDisabledUtc", "adminDisabledUtc"),
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
                ? at
                : null,
            Priority = int.TryParse(ReadString(account, "Priority", "priority"),
                System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var priority)
                ? priority
                : 0,
            Domains = account.TryGetValue("Domains", out var domains) || account.TryGetValue("domains", out domains)
                ? ReadStringList(domains)
                : [],
            Permissions = account.TryGetValue("Permissions", out var permissions) || account.TryGetValue("permissions", out permissions)
                ? ReadPermissions(permissions)
                : AccountPermissions.All,
            ProviderConfig = providerConfig
        };
    }

    /// <summary>
    /// Reads the Permissions block. A flag that the file leaves out is granted, so that configs
    /// written before permissions existed keep every capability they had.
    /// </summary>
    private static AccountPermissions ReadPermissions(JsonElement block)
    {
        var permissions = AccountPermissions.All;
        var flags = ReadProviderConfig(block);
        foreach (var permission in AccountPermissions.AllPermissions)
        {
            if (flags.TryGetValue(AccountPermissions.ToPropertyName(permission), out var text) && bool.TryParse(text, out var granted))
                permissions = permissions.With(permission, granted);
        }
        return permissions;
    }

    private static List<string> ReadStringList(JsonElement list) =>
        list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(AsString).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).ToList()
            : [];

    private static ConfirmedProvider? ReadConfirmedProvider(IReadOnlyDictionary<string, JsonElement> account)
    {
        if (!(account.TryGetValue("ConfirmedProvider", out var value) || account.TryGetValue("confirmedProvider", out value)) ||
            value.ValueKind != JsonValueKind.Object)
            return null;

        var entry = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in value.EnumerateObject())
            entry.TryAdd(property.Name, property.Value);
        return new ConfirmedProvider
        {
            Fingerprint = ReadString(entry, "Fingerprint") ?? "",
            Settings = entry.TryGetValue("Settings", out var settings) ? ReadProviderConfig(settings) : [],
            ConfirmedUtc = DateTimeOffset.TryParse(ReadString(entry, "ConfirmedUtc"),
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
                ? at
                : null
        };
    }

    /// <summary>
    /// The properties of an account entry that a command which writes the entry again (for
    /// example a CLI <c>add-*</c> command for an existing ID) must keep: who owns the account
    /// and an administrator's disable. Both spellings, because a hand-edited file may use either.
    /// The provider record link (<see cref="ProviderIdProperties"/>) is kept only when
    /// <see cref="WhyProviderLinkIsDropped"/> allows it.
    /// </summary>
    public static readonly IReadOnlyList<string> KeptOnReplace =
    [
        "Owner", "owner",
        "OrganizationId", "organizationId",
        "AdminDisabled", "adminDisabled",
        "AdminDisabledBy", "adminDisabledBy",
        "AdminDisabledUtc", "adminDisabledUtc"
    ];

    /// <summary>Both spellings of the provider record link.</summary>
    public static readonly IReadOnlyList<string> ProviderIdProperties = ["ProviderId", "providerId"];

    /// <summary>Both spellings of the owner's confirmation of the provider record. It is kept with the link, and only with it.</summary>
    public static readonly IReadOnlyList<string> ConfirmedProviderProperties = ["ConfirmedProvider", "confirmedProvider"];

    /// <summary>
    /// Why an account that is written again with new settings cannot keep its provider record,
    /// or null when it can. The record's settings win over the account's, so the link stays only
    /// when the record would not change or refuse any of the new values: the record exists and
    /// has the same type, every provider-level value of the new entry is equal to the record's,
    /// and every host that the entry sets is allowed.
    /// </summary>
    /// <param name="replacement">The new entry, with its provider type and settings.</param>
    /// <param name="record">The record that the old entry used, or null when it is missing.</param>
    /// <param name="unprotectSecret">Decrypts the record's client secret, to compare it. When null, a secret in the new entry drops the link.</param>
    public static string? WhyProviderLinkIsDropped(
        AccountInfo replacement, ProviderDefinition? record, Func<string, string>? unprotectSecret = null)
    {
        if (record is null ||
            !string.Equals(record.OrganizationId, replacement.OrganizationId, StringComparison.Ordinal))
            return "the provider record no longer exists";
        if (!ProviderTypes.AreSame(record.Type, replacement.Provider))
            return $"the provider record is for {record.Type} accounts";

        var recordSettings = EffectiveProviderConfig.RecordSettings(record);
        foreach (var (key, value) in replacement.ProviderConfig)
        {
            if (string.IsNullOrWhiteSpace(value))
                continue;

            if (string.Equals(key, EffectiveProviderConfig.ClientSecretKey, StringComparison.OrdinalIgnoreCase))
            {
                if (!SameSecret(value, record.ClientSecret, unprotectSecret))
                    return "the client secret is different from the provider record's";
                continue;
            }

            // The record's value wins, so a different value in the new entry would be ignored.
            if (recordSettings.TryGetValue(key, out var recordValue))
            {
                if (!ProviderFingerprint.SameValue(key, recordValue, value))
                    return $"'{key}' is different from the provider record's";
                continue;
            }

            // The record does not set the key. Only the account's own keys may be in the entry.
            if (!EffectiveProviderConfig.IsAccountKey(record.Type, key))
                return $"'{key}' is not in the provider record";
        }

        if (EffectiveProviderConfig.FindDisallowedHosts(replacement.ProviderConfig, record) is { Count: > 0 } hosts)
            return $"the provider record does not allow the host in {string.Join(", ", hosts)}";

        return null;
    }

    private static bool SameSecret(string value, string? stored, Func<string, string>? unprotectSecret)
    {
        if (string.IsNullOrEmpty(stored) || unprotectSecret is null)
            return false;
        try
        {
            return string.Equals(unprotectSecret(stored), value, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the provider records of the <c>Adjutant</c> section (the <c>Providers</c> array,
    /// PascalCase or camelCase names). Entries without an ID or a type are left out.
    /// Values are read as the configuration binder reads them.
    /// </summary>
    public static List<ProviderDefinition> ReadProviders(JsonElement adjutantSection)
    {
        if (adjutantSection.ValueKind != JsonValueKind.Object ||
            !(adjutantSection.TryGetProperty("Providers", out var providers) ||
              adjutantSection.TryGetProperty("providers", out providers)))
            return [];

        return ReadProviderList(providers);
    }

    /// <summary>Reads the <c>Providers</c> array itself (see <see cref="ReadProviders"/>).</summary>
    public static List<ProviderDefinition> ReadProviderList(JsonElement providers)
    {
        var result = new List<ProviderDefinition>();
        if (providers.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var element in providers.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
                continue;

            var entry = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
                entry.TryAdd(property.Name, property.Value);

            var id = ReadString(entry, "Id");
            var type = ReadString(entry, "Type");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(type))
                continue;

            result.Add(new ProviderDefinition
            {
                Id = id,
                DisplayName = ReadString(entry, "DisplayName") ?? id,
                Type = type,
                OrganizationId = ReadString(entry, "OrganizationId") ?? AccountInfo.DefaultOrganizationId,
                // The binder reads "false" in any case as false; anything else keeps the default.
                Enabled = !bool.TryParse(ReadString(entry, "Enabled"), out var enabled) || enabled,
                Settings = entry.TryGetValue("Settings", out var settings)
                    ? ReadProviderConfig(settings)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                ClientSecret = ReadString(entry, "ClientSecret"),
                AllowedHosts = entry.TryGetValue("AllowedHosts", out var hosts) ? ReadStringList(hosts) : []
            });
        }
        return result;
    }

    /// <summary>
    /// Resolves the account's <see cref="AccountInfo.ProviderId"/> against
    /// <paramref name="providers"/> with <see cref="EffectiveProviderConfig.Resolve"/>, as the
    /// server does. When two records have the same ID, the first one wins.
    /// </summary>
    /// <param name="unprotectSecret">Decrypts the record's client secret. Null keeps it encrypted.</param>
    public static EffectiveAccount ResolveAccount(
        AccountInfo account, IReadOnlyList<ProviderDefinition> providers, Func<string, string>? unprotectSecret)
    {
        var provider = string.IsNullOrWhiteSpace(account.ProviderId)
            ? null
            : providers.FirstOrDefault(p => string.Equals(p.Id, account.ProviderId, StringComparison.OrdinalIgnoreCase));
        return EffectiveProviderConfig.Resolve(account, provider, unprotectSecret);
    }

    /// <summary>
    /// A short reason why the provider record of an account cannot be used, for example
    /// "provider record 'contoso' is disabled". Null when the account can be used.
    /// </summary>
    public static string? DescribeProviderProblem(EffectiveAccount effective)
    {
        var id = effective.Account.ProviderId;
        return effective.Status switch
        {
            ProviderLinkStatus.Missing => $"provider record '{id}' does not exist in this organization",
            ProviderLinkStatus.Disabled => $"provider record '{id}' is disabled",
            ProviderLinkStatus.TypeMismatch => $"provider record '{id}' is for another provider type",
            ProviderLinkStatus.HostNotAllowed => $"the account sets a host that provider record '{id}' does not allow",
            ProviderLinkStatus.SecretUnreadable => $"the client secret of provider record '{id}' cannot be decrypted",
            ProviderLinkStatus.Unconfirmed =>
                $"the settings of provider record '{id}' changed, and the account's owner has not confirmed them",
            _ => null
        };
    }
}
