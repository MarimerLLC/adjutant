using Adjutant.Core.Prompts;
using Adjutant.Core.Providers;
using Adjutant.Core.Providers.Dav;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using Adjutant.Core.Tools;
using Adjutant.Core.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Adjutant.Core.Configuration;

/// <summary>
/// Extension methods for configuring Adjutant services
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds Adjutant core services to the dependency injection container
    /// </summary>
    public static IServiceCollection AddAdjutantCore(this IServiceCollection services)
    {
        // Register authentication services
        services.AddSingleton<IM365AuthenticationService, M365AuthenticationService>();
        services.AddSingleton<IGoogleAuthenticationService, GoogleAuthenticationService>();

        // Register provider services
        services.AddSingleton<IM365ProviderService, M365ProviderService>();
        services.AddSingleton<IGoogleProviderService, GoogleProviderService>();
        services.AddSingleton<IOutlookComProviderService, OutlookComProviderService>();
        services.AddSingleton<IIcsProviderService, IcsProviderService>();
        services.AddSingleton<IJsonCalendarProviderService, JsonCalendarProviderService>();
        services.AddSingleton<IImapProviderService, ImapProviderService>();
        services.AddSingleton<IExchangeProviderService, ExchangeEwsProviderService>();
        services.AddSingleton<DavHttpClient>();
        services.AddSingleton<DavDiscovery>();
        services.AddSingleton<IDavProviderService, DavProviderService>();
        services.AddSingleton<IProviderServiceFactory, ProviderServiceFactory>();

        // DataProtection + PasswordProtector for at-rest encryption of provider passwords
        services.AddAdjutantDataProtection();

        // Every client that connects to a configured host goes through the SSRF guard. The guarded
        // handlers set UseProxy = false, so the guard checks the target and not a proxy.
        // The ICS service follows redirects itself, so each hop is checked against the account's
        // provider record (IcsProviderService.FetchIcsAsync).
        services.AddHttpClient(IcsProviderService.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var handler = GuardedHandler(sp);
                handler.AllowAutoRedirect = false;
                return handler;
            });

        // EWS uses the platform TLS stack (Schannel on Windows), which supports the
        // cipher suites required by some on-premises Exchange/IIS installations. The handler is
        // pooled across accounts, so cookies are off: a session cookie from one mailbox must not
        // ride along with another account's Basic credentials to the same server.
        services.AddHttpClient(ExchangeEwsProviderService.ClientName, client => client.Timeout = TimeSpan.FromSeconds(60))
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var handler = GuardedHandler(sp);
                handler.UseCookies = false;
                return handler;
            });

        // DAV client follows redirects manually inside DavHttpClient. The handler is pooled
        // across accounts, so cookies are off: a session cookie set for one account must not
        // ride along with another account's Basic credentials.
        services.AddHttpClient(DavHttpClient.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var handler = GuardedHandler(sp);
                handler.AllowAutoRedirect = false;
                handler.UseCookies = false;
                return handler;
            });

        // Register HttpClient for unsubscribe requests. The email's sender picks this URL, so it
        // stays public-only: the allowlist is for the operator's own servers, and a sender must
        // not reach them.
        services.AddHttpClient("Unsubscribe", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
        }).ConfigurePrimaryHttpMessageHandler(sp => NetworkGuard.CreateHandler(() => null, GuardLogger(sp)));

        // Register unsubscribe executor
        services.AddSingleton<UnsubscribeExecutor>();

        // Register account registry
        services.AddSingleton<IAccountRegistry, AccountRegistry>();
        services.TryAddSingleton<IMcpCallerContextAccessor, UnrestrictedMcpCallerContextAccessor>();
        services.TryAddSingleton<IAccountOwnerStatus, AllOwnersEnabled>();
        services.AddKeyedSingleton<IAccountRegistry, McpAccountRegistry>(McpAccountRegistry.ServiceKey);

        // Attachment store (in-memory; eviction sweeper is registered by the
        // HTTP server only — stdio mode never uploads, so lazy expiry on
        // consume is sufficient there).
        services.AddOptions<AttachmentStoreOptions>()
            .Validate(options => options.IsValid(),
                $"{AttachmentStoreOptions.SectionName} is not valid: MaxBytesPerAttachment and Ttl must be greater than zero, " +
                "and MaxBytesPerOwner and MaxTotalBytes must be at least MaxBytesPerAttachment.")
            .ValidateOnStart();
        services.AddSingleton<IAttachmentStore, InMemoryAttachmentStore>();

        // Register MCP tools (method-based pattern - just register the classes)
        services.AddSingleton<ListAccountsTool>();
        services.AddSingleton<GetGuideTool>();
        services.AddSingleton<GetEmailsTool>();
        services.AddSingleton<GetEmailDetailsTool>();
        services.AddSingleton<GetEmailAttachmentTool>();
        services.AddSingleton<SearchEmailsTool>();
        services.AddSingleton<SendEmailTool>();
        services.AddSingleton<EmailDraftTools>();
        services.AddSingleton<DeleteEmailTool>();
        services.AddSingleton<MarkEmailAsReadTool>();
        services.AddSingleton<MoveEmailTool>();
        services.AddSingleton<BulkDeleteEmailsTool>();
        services.AddSingleton<BulkMarkEmailsAsReadTool>();
        services.AddSingleton<BulkMoveEmailsTool>();
        services.AddSingleton<ListCalendarsTool>();
        services.AddSingleton<GetCalendarEventsTool>();
        services.AddSingleton<GetCalendarEventDetailsTool>();
        services.AddSingleton<CreateEventTool>();
        services.AddSingleton<UpdateEventTool>();
        services.AddSingleton<FindAvailableTimesTool>();
        services.AddSingleton<DeleteEventTool>();
        services.AddSingleton<RespondToEventTool>();
        services.AddSingleton<GetUnsubscribeInfoTool>();
        services.AddSingleton<UnsubscribeFromEmailTool>();
        services.AddSingleton<GetContactsTool>();
        services.AddSingleton<SearchContactsTool>();
        services.AddSingleton<GetContactDetailsTool>();
        services.AddSingleton<CreateContactTool>();
        services.AddSingleton<UpdateContactTool>();
        services.AddSingleton<DeleteContactTool>();

        // Register MCP prompts
        services.AddSingleton<CalendarPrompts>();
        services.AddSingleton<EmailPrompts>();
        services.AddSingleton<ContactPrompts>();

        return services;
    }

    private static SocketsHttpHandler GuardedHandler(IServiceProvider services)
    {
        var configuration = services.GetRequiredService<IOptionsMonitor<AdjutantConfiguration>>();
        return NetworkGuard.CreateHandler(() => configuration.CurrentValue.Network.AllowedPrivateHosts, GuardLogger(services));
    }

    private static ILogger GuardLogger(IServiceProvider services) =>
        services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(NetworkGuard).FullName!);
}
