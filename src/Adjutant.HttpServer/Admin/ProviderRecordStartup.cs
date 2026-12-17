using Adjutant.Auth;

namespace Adjutant.HttpServer.Admin;

/// <summary>
/// Runs the one-time upgrade to provider records at startup.
/// </summary>
public static class ProviderRecordStartup
{
    /// <summary>
    /// Creates provider records for the OAuth accounts that do not have one yet (see
    /// <see cref="IProviderConfigurationService.MigrateInlineProvidersAsync"/>). A failure is
    /// logged and does not stop the server: the accounts keep their inline settings and work as before.
    /// </summary>
    public static void MigrateProviderRecords(this WebApplication app)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ProviderRecordStartup));
        try
        {
            app.Services.GetRequiredService<IProviderConfigurationService>()
                .MigrateInlineProvidersAsync()
                .GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not move accounts to provider records. They keep working with their own settings.");
        }
    }
}
