using Adjutant.Core.Models;

namespace Adjutant.Core.Configuration;

/// <summary>
/// Root configuration for Adjutant
/// </summary>
public class AdjutantConfiguration
{
    /// <summary>Name of the appsettings.json section this class binds to.</summary>
    public const string SectionName = "Adjutant";

    /// <summary>Prefix for environment variables that override configuration.</summary>
    public const string EnvironmentPrefix = "ADJUTANT_";

    /// <summary>
    /// List of configured accounts
    /// </summary>
    public List<AccountInfo> Accounts { get; set; } = new();

    /// <summary>
    /// Provider records that accounts refer to with <see cref="AccountInfo.ProviderId"/>.
    /// </summary>
    public List<ProviderDefinition> Providers { get; set; } = new();

    /// <summary>
    /// Telemetry configuration
    /// </summary>
    public TelemetryConfiguration Telemetry { get; set; } = new();

    /// <summary>
    /// External base URL for OAuth redirect URIs (e.g. "https://adjutant.tail920062.ts.net").
    /// When set, this overrides auto-detection from request headers.
    /// Normally set in appsettings.json. The environment-variable form is
    /// ADJUTANT_Adjutant__ExternalBaseUrl: configuration is loaded with
    /// AddEnvironmentVariables("ADJUTANT_"), so the prefix is stripped and the
    /// remainder still has to name the Adjutant section.
    /// </summary>
    public string? ExternalBaseUrl { get; set; }

    /// <summary>
    /// Settings for the MCP protocol endpoint itself (as opposed to the accounts it serves).
    /// </summary>
    public McpEndpointConfiguration Mcp { get; set; } = new();

    /// <summary>
    /// Settings for the connections to account servers and from reverse proxies.
    /// </summary>
    public NetworkConfiguration Network { get; set; } = new();

    /// <summary>
    /// Settings for the drafts that agents create.
    /// </summary>
    public DraftsConfiguration Drafts { get; set; } = new();

    /// <summary>
    /// The webhook that the HTTP server calls when new mail arrives. Off by default.
    /// </summary>
    public NewMailWebhookConfiguration NewMailWebhook { get; set; } = new();
}

/// <summary>
/// Settings for the new mail webhook. Only the server's operator sets them (configuration file or
/// environment), never a console user.
/// </summary>
public class NewMailWebhookConfiguration
{
    /// <summary>The http(s) address that gets a POST request for new mail. Empty turns the webhook off.</summary>
    public string? Url { get; set; }

    /// <summary>
    /// Headers to send with each request, for example <c>Authorization</c>. Values are secrets and
    /// are never logged. The environment-variable form is
    /// ADJUTANT_Adjutant__NewMailWebhook__Headers__Authorization.
    /// </summary>
    public Dictionary<string, string> Headers { get; set; } = [];

    /// <summary>
    /// IDs of the accounts to watch. Accounts are listed one by one because the server can also
    /// hold accounts of other users, whose mail must not be reported to this webhook by accident.
    /// </summary>
    public List<string> Accounts { get; set; } = [];

    /// <summary>
    /// Seconds between checks of an account whose server can't announce new mail (IMAP IDLE).
    /// </summary>
    public int PollIntervalSeconds { get; set; } = 60;
}

/// <summary>
/// Settings for agent-created drafts.
/// </summary>
public class DraftsConfiguration
{
    /// <summary>The marker name used when none is configured.</summary>
    public const string DefaultMarkerName = "Adjutant";

    /// <summary>
    /// The name of the marker put on every draft an agent creates, so the person can find them
    /// all in one place: a category on Microsoft 365, Outlook.com and Exchange, a label on Gmail,
    /// and a keyword on IMAP (with a <c>$</c> prefix). Empty turns the marker off. The marker is
    /// never written as a header, because headers travel with the sent mail. The
    /// environment-variable form is ADJUTANT_Adjutant__Drafts__MarkerName.
    /// </summary>
    public string? MarkerName { get; set; } = DefaultMarkerName;
}

/// <summary>
/// Settings for the connections to account servers and from reverse proxies.
/// </summary>
public class NetworkConfiguration
{
    /// <summary>
    /// Hosts that may resolve to a private or reserved address. By default the server connects
    /// only to public addresses, so a configured URL can't reach its own network (SSRF).
    /// Each entry is a host name (case-insensitive), an IP address or a CIDR network such as
    /// 192.168.1.0/24. An allowed host name may connect to any address it resolves to. The
    /// environment-variable form is ADJUTANT_Adjutant__Network__AllowedPrivateHosts__0.
    /// </summary>
    public List<string> AllowedPrivateHosts { get; set; } = [];

    /// <summary>
    /// Reverse proxies whose X-Forwarded-For, -Proto and -Host headers the HTTP server
    /// believes: IP addresses or CIDR networks. A proxy on the same host (loopback) always counts.
    /// Read at startup. The environment-variable form is ADJUTANT_Adjutant__Network__TrustedProxies__0.
    /// </summary>
    public List<string> TrustedProxies { get; set; } = [];
}

/// <summary>
/// Transport-level settings for the MCP and attachment endpoints.
/// </summary>
public class McpEndpointConfiguration
{
    /// <summary>
    /// Whether MCP and attachment requests must present a valid API key.
    ///
    /// Defaults to true. Setting it to false leaves the endpoints open to anyone who can reach
    /// them, which is only defensible when the server is confined to a private network — it is
    /// never safe for a publicly reachable deployment such as a Tailscale Funnel endpoint.
    /// </summary>
    public bool RequireApiKey { get; set; } = true;

    /// <summary>
    /// Whether MCP clients may also connect with OAuth (the MCP authorization spec): the server
    /// acts as its own authorization server, and the owner approves each client after signing in
    /// to the admin console with Google or Microsoft.
    ///
    /// Defaults to true, but OAuth is only offered while an admin sign-in provider is configured,
    /// since without one nobody could complete the sign-in. API keys keep working either way.
    /// </summary>
    public bool EnableOAuth { get; set; } = true;

    /// <summary>
    /// Optional base64 PKCS#12 certificate (with private key) that signs OAuth tokens. When unset,
    /// a key is generated on first start and kept in the data directory.
    /// </summary>
    public string? SigningCertificate { get; set; }

    /// <summary>
    /// Optional base64 PKCS#12 certificate (with private key) that encrypts OAuth tokens. When
    /// unset, a key is generated on first start and kept in the data directory.
    /// </summary>
    public string? EncryptionCertificate { get; set; }
}

/// <summary>
/// Telemetry configuration
/// </summary>
public class TelemetryConfiguration
{
    /// <summary>
    /// Whether telemetry is enabled
    /// </summary>
    public bool Enabled { get; set; } = true;
    
    /// <summary>
    /// OTLP endpoint for OpenTelemetry export (if specified)
    /// </summary>
    public string? OtlpEndpoint { get; set; }
    
    /// <summary>
    /// Minimum log level
    /// </summary>
    public string MinimumLevel { get; set; } = "Information";
}
