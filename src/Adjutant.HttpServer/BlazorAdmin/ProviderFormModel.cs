using System.ComponentModel.DataAnnotations;
using Adjutant.Core.Models;
using Adjutant.Core.Providers.Dav;

namespace Adjutant.HttpServer.BlazorAdmin;

/// <summary>
/// Form model for adding or editing a provider record on the Providers page.
/// The client secret is write-only: the form never shows the stored value, and an empty field
/// keeps it.
/// </summary>
public class ProviderFormModel
{
    [Required(ErrorMessage = "Provider record ID is required.")]
    [RegularExpression(@"^[a-z0-9][a-z0-9\-_]*$",
        ErrorMessage = "Provider record ID must contain only lowercase letters, digits, hyphens, and underscores.")]
    public string Id { get; set; } = "";

    [Required(ErrorMessage = "Display name is required.")]
    public string DisplayName { get; set; } = "";

    public string Type { get; set; } = ProviderTypes.Microsoft365;

    public bool Enabled { get; set; } = true;

    public string OrganizationId { get; set; } = AccountInfo.DefaultOrganizationId;

    // Microsoft 365 / Outlook.com / Google
    public string TenantId { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string Scopes { get; set; } = "";

    /// <summary>A new client secret. Empty keeps the stored one.</summary>
    public string ClientSecret { get; set; } = "";

    /// <summary>True when the record already has a client secret (the value is never loaded).</summary>
    public bool HasStoredSecret { get; private set; }

    // IMAP/SMTP
    public string ImapHost { get; set; } = "";
    public string ImapPort { get; set; } = "";
    public string SmtpHost { get; set; } = "";
    public string SmtpPort { get; set; } = "";

    // Exchange
    public string EwsUrl { get; set; } = "";

    // CalDAV / CardDAV
    public string DavPreset { get; set; } = "";
    public string CalDavUrl { get; set; } = "";
    public string CardDavUrl { get; set; } = "";

    /// <summary>Allowed hosts, one per line or separated by commas.</summary>
    public string AllowedHosts { get; set; } = "";

    public string NormalizedType => ProviderTypes.Normalize(Type) ?? Type;

    // The keys the form edits. Other stored settings (added by hand in the file) are kept as they are.
    private static readonly HashSet<string> FormKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "tenantId", "clientId", "scopes", "imapHost", "imapPort", "smtpHost", "smtpPort",
        "ewsUrl", "preset", "caldavUrl", "carddavUrl"
    };

    private Dictionary<string, string> _otherSettings = new(StringComparer.OrdinalIgnoreCase);

    public bool IsOAuth => ProviderTypes.IsOAuth(Type);

    public bool IsCredentialOnly => ProviderTypes.IsCredentialOnly(Type);

    /// <summary>Loads a stored record. The client secret stays empty.</summary>
    public static ProviderFormModel FromDefinition(ProviderDefinition provider)
    {
        string Get(string key) => provider.Settings.GetValueOrDefault(key) ?? "";

        return new ProviderFormModel
        {
            Id = provider.Id,
            DisplayName = provider.DisplayName,
            Type = ProviderTypes.Normalize(provider.Type) ?? provider.Type,
            Enabled = provider.Enabled,
            OrganizationId = provider.OrganizationId,
            TenantId = Get("tenantId"),
            ClientId = Get("clientId"),
            Scopes = Get("scopes"),
            HasStoredSecret = !string.IsNullOrEmpty(provider.ClientSecret),
            ImapHost = Get("imapHost"),
            ImapPort = Get("imapPort"),
            SmtpHost = Get("smtpHost"),
            SmtpPort = Get("smtpPort"),
            EwsUrl = Get("ewsUrl"),
            DavPreset = Get("preset"),
            CalDavUrl = Get("caldavUrl"),
            CardDavUrl = Get("carddavUrl"),
            AllowedHosts = string.Join(Environment.NewLine, provider.AllowedHosts),
            _otherSettings = provider.Settings
                .Where(kv => !FormKeys.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase)
        };
    }

    /// <summary>
    /// Builds the record to save. <see cref="ProviderDefinition.ClientSecret"/> is the new
    /// plain-text secret, or null to keep the stored one; the storage service encrypts it.
    /// </summary>
    public ProviderDefinition ToDefinition()
    {
        var type = NormalizedType;
        var settings = new Dictionary<string, string>(_otherSettings, StringComparer.OrdinalIgnoreCase);

        void Set(string key, string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                settings[key] = value.Trim();
        }

        switch (type)
        {
            case ProviderTypes.Microsoft365 or ProviderTypes.OutlookCom:
                Set("tenantId", TenantId);
                Set("clientId", ClientId);
                Set("scopes", Scopes);
                break;
            case ProviderTypes.Google:
                Set("clientId", ClientId);
                // The form has no scopes field for Google. A value that was added by hand in the
                // file is written back unchanged, because "scopes" is a form key and is not kept
                // with the other settings.
                Set("scopes", Scopes);
                break;
            case ProviderTypes.Imap:
                Set("imapHost", ImapHost);
                Set("imapPort", ImapPort);
                Set("smtpHost", SmtpHost);
                Set("smtpPort", SmtpPort);
                break;
            case ProviderTypes.Exchange:
                Set("ewsUrl", EwsUrl);
                break;
            case ProviderTypes.Dav:
                Set("preset", DavPreset);
                Set("caldavUrl", CalDavUrl);
                Set("carddavUrl", CardDavUrl);
                break;
            case ProviderTypes.Json:
                // The app registration that OneDrive-backed JSON accounts sign in with. "tenantId"
                // and "clientId" are form keys, so they are not kept with the other settings and
                // must be written here; without this, saving the record would drop them and break
                // those accounts.
                Set("tenantId", TenantId);
                Set("clientId", ClientId);
                break;
        }

        return new ProviderDefinition
        {
            Id = Id.Trim(),
            DisplayName = DisplayName.Trim(),
            Type = type,
            OrganizationId = OrganizationId,
            Enabled = Enabled,
            Settings = settings,
            ClientSecret = type == ProviderTypes.Google && !string.IsNullOrWhiteSpace(ClientSecret)
                ? ClientSecret.Trim()
                : null,
            AllowedHosts = IsCredentialOnly ? ParseAllowedHosts() : []
        };
    }

    public List<string> ParseAllowedHosts() =>
        AllowedHosts
            .Split([',', '\n', '\r', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

    /// <summary>The DAV presets the form offers. Empty means "no preset" (allowlist only).</summary>
    public static readonly IReadOnlyList<(string Value, string Label)> DavPresets =
    [
        ("", "None (users enter the server URL)"),
        (DavHostPolicy.PresetIcloud, "iCloud"),
        (DavHostPolicy.PresetIcloudCn, "iCloud (China)"),
        (DavHostPolicy.PresetFastmail, "Fastmail"),
        (DavHostPolicy.PresetNextcloud, "Nextcloud"),
        (DavHostPolicy.PresetGeneric, "Custom / Generic")
    ];

    /// <summary>The name of a provider type, as the console shows it.</summary>
    public static string TypeDisplayName(string? type) => ProviderTypes.Normalize(type) switch
    {
        ProviderTypes.Microsoft365 => "Microsoft 365",
        ProviderTypes.OutlookCom => "Outlook.com",
        ProviderTypes.Google => "Google",
        ProviderTypes.Imap => "IMAP/SMTP",
        ProviderTypes.Exchange => "Exchange (on-premises)",
        ProviderTypes.Dav => "CalDAV / CardDAV",
        ProviderTypes.Ics => "ICS Feed",
        ProviderTypes.Json => "JSON File",
        _ => type ?? ""
    };
}
