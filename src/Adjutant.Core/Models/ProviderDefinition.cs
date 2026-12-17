namespace Adjutant.Core.Models;

/// <summary>
/// A provider record: the settings that many accounts share, such as the OAuth app
/// registration (client ID, tenant, client secret) or the server of a mail or DAV service.
/// An account refers to a record with <see cref="AccountInfo.ProviderId"/> and keeps only its
/// own values (user name, password, mailbox URL). Records live in <c>Adjutant:Providers</c>
/// in the same file as the accounts.
/// </summary>
public class ProviderDefinition
{
    /// <summary>Unique identifier, for example "contoso-m365".</summary>
    public required string Id { get; init; }

    /// <summary>Name shown in the console, for example "Contoso Microsoft 365".</summary>
    public required string DisplayName { get; init; }

    /// <summary>
    /// Provider type: one of <see cref="ProviderTypes.All"/> ("microsoft365", "outlook.com",
    /// "google", "imap", "dav", "exchange", "ics", "json"). Aliases are accepted and normalized
    /// with <see cref="ProviderTypes.Normalize"/>.
    /// </summary>
    public required string Type { get; init; }

    public string OrganizationId { get; init; } = AccountInfo.DefaultOrganizationId;

    /// <summary>
    /// When false, every account that uses this record stops: the registry loads it as disabled
    /// and without provider settings.
    /// </summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// Provider-level settings, with the same keys as an account's <c>ProviderConfig</c>:
    /// <c>clientId</c>, <c>tenantId</c>, <c>scopes</c>, <c>ewsUrl</c>, <c>imapHost</c>,
    /// <c>smtpHost</c>, ports, DAV <c>preset</c> and <c>caldavUrl</c>. Keys are compared
    /// case-insensitively. A key set here always wins over the same key on an account.
    /// </summary>
    public Dictionary<string, string> Settings
    {
        get => _settings;
        init => _settings = value is null
            ? new(StringComparer.OrdinalIgnoreCase)
            : ReferenceEquals(value.Comparer, StringComparer.OrdinalIgnoreCase)
                ? value
                : new Dictionary<string, string>(value, StringComparer.OrdinalIgnoreCase);
    }

    private Dictionary<string, string> _settings = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The OAuth client secret (Google), stored encrypted with <c>PasswordProtector</c>
    /// ("ENC:" prefix). The console never shows it again after it is saved.
    /// </summary>
    public string? ClientSecret { get; init; }

    /// <summary>
    /// For credential-only types (imap, dav, exchange, ics): the hosts that an account may
    /// enter itself. Each entry is an exact host name, a wildcard such as <c>*.example.com</c>
    /// (which matches sub-domains, not example.com itself), or <c>*</c> for any host (for a
    /// household server). The hosts that the record itself sets are always allowed. The network
    /// guard still blocks private addresses below this list.
    /// </summary>
    public List<string> AllowedHosts { get; init; } = [];

    /// <summary>
    /// True when <paramref name="host"/> matches an entry of <see cref="AllowedHosts"/>.
    /// The comparison ignores case and a trailing dot.
    /// </summary>
    public bool IsHostAllowed(string? host) => MatchesAny(host, AllowedHosts);

    /// <summary>True when <paramref name="host"/> matches one of <paramref name="patterns"/>.</summary>
    public static bool MatchesAny(string? host, IEnumerable<string> patterns)
    {
        var normalized = NormalizeHost(host);
        if (normalized is null)
            return false;

        foreach (var pattern in patterns)
        {
            var entry = NormalizeHost(pattern);
            if (entry is null)
                continue;

            if (entry == "*")
                return true;

            if (entry.StartsWith("*.", StringComparison.Ordinal))
            {
                // "*.example.com" matches "a.example.com" and "a.b.example.com", not "example.com".
                if (normalized.Length > entry.Length - 1 &&
                    normalized.EndsWith(entry[1..], StringComparison.Ordinal))
                    return true;
            }
            else if (string.Equals(normalized, entry, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Checks one AllowedHosts entry: an exact host name, <c>*.</c> followed by a host name
    /// with at least one dot, or <c>*</c> alone. Returns an error message, or null when the entry is valid.
    /// </summary>
    public static string? ValidateHostPattern(string? pattern)
    {
        var entry = NormalizeHost(pattern);
        if (entry is null)
            return "An allowed host must not be empty.";
        if (entry == "*")
            return null;

        var host = entry.StartsWith("*.", StringComparison.Ordinal) ? entry[2..] : entry;
        if (host.Contains('*'))
            return $"'{pattern}' is not valid. Use an exact host or '*.example.com'.";
        if (entry.StartsWith("*.", StringComparison.Ordinal) && !host.Contains('.'))
            return $"'{pattern}' is too broad. A wildcard needs a domain with a dot, such as '*.example.com'.";
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
            return $"'{pattern}' is not a valid host name.";

        return null;
    }

    private static string? NormalizeHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return null;
        return host.Trim().TrimEnd('.').ToLowerInvariant();
    }
}

/// <summary>
/// The provider types and their aliases.
/// </summary>
public static class ProviderTypes
{
    public const string Microsoft365 = "microsoft365";
    public const string OutlookCom = "outlook.com";
    public const string Google = "google";
    public const string Imap = "imap";
    public const string Dav = "dav";
    public const string Exchange = "exchange";
    public const string Ics = "ics";
    public const string Json = "json";

    /// <summary>The canonical type names, in the order the console shows them.</summary>
    public static readonly IReadOnlyList<string> All =
        [Microsoft365, OutlookCom, Google, Imap, Exchange, Dav, Ics, Json];

    /// <summary>
    /// Returns the canonical type for a provider name or alias ("m365", "gmail", "caldav",
    /// "ews", ...), or null when the name is not known.
    /// </summary>
    public static string? Normalize(string? provider) => provider?.Trim().ToLowerInvariant() switch
    {
        "microsoft365" or "m365" => Microsoft365,
        "outlook.com" or "outlook" or "hotmail" => OutlookCom,
        "google" or "gmail" or "google workspace" => Google,
        "imap" or "imap-smtp" => Imap,
        "dav" or "caldav" or "carddav" => Dav,
        "exchange" or "ews" or "exchange-ews" or "on-prem-exchange" => Exchange,
        "ics" or "icalendar" => Ics,
        "json" or "json-calendar" => Json,
        _ => null
    };

    /// <summary>True for the types that sign in with OAuth (Microsoft and Google).</summary>
    public static bool IsOAuth(string? provider) =>
        Normalize(provider) is Microsoft365 or OutlookCom or Google;

    /// <summary>
    /// True for the types where the account holds its own credential or URL (imap, dav,
    /// exchange, ics). For these types a provider record can carry <see cref="ProviderDefinition.AllowedHosts"/>.
    /// </summary>
    public static bool IsCredentialOnly(string? provider) =>
        Normalize(provider) is Imap or Dav or Exchange or Ics;

    /// <summary>True when the two names refer to the same provider type.</summary>
    public static bool AreSame(string? a, string? b)
    {
        var left = Normalize(a);
        return left is not null && left == Normalize(b);
    }
}
