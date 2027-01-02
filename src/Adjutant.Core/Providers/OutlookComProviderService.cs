using Adjutant.Core.Services;
using Microsoft.Extensions.Logging;

namespace Adjutant.Core.Providers;

/// <summary>
/// Provider for personal Microsoft accounts. They use the same Microsoft Graph API, sign-in and
/// default scopes as Microsoft 365 accounts.
/// </summary>
public class OutlookComProviderService(
    ILogger<OutlookComProviderService> logger,
    IM365AuthenticationService authService,
    IAccountRegistry accountRegistry)
    : M365ProviderService(logger, authService, accountRegistry), IOutlookComProviderService
{
}
