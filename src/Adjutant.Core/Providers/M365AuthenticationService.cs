using System.Collections.Concurrent;
using Adjutant.Core.Services;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;
using Microsoft.Extensions.Logging;

namespace Adjutant.Core.Providers;

/// <summary>
/// M365 authentication service using MSAL with per-account token caching
/// </summary>
public class M365AuthenticationService : IM365AuthenticationService
{
    private readonly ILogger<M365AuthenticationService> _logger;
    private readonly ConcurrentDictionary<string, (IPublicClientApplication App, M365TokenCachePersistence Cache)> _apps =
        new(StringComparer.OrdinalIgnoreCase);

    public M365AuthenticationService(ILogger<M365AuthenticationService> logger, IAccountRegistry? accountRegistry = null)
    {
        _logger = logger;
        // The CLI has no account registry; there each command builds its client once.
        // An account that was removed or reconfigured must not keep its in-memory client.
        accountRegistry?.OnAccountChanged(ForgetAccount);
    }

    /// <inheritdoc/>
    public void ForgetAccount(string accountId)
    {
        if (!_apps.TryRemove(accountId, out var entry))
            return;

        // A call that already holds this client keeps it. Forgetting its cache stops that call
        // from writing tokens back to the store after the store is cleared; a write in progress
        // finishes first.
        entry.Cache.Forget();
    }

    /// <inheritdoc/>
    public async Task<string> AuthenticateInteractiveAsync(
        string tenantId,
        string clientId,
        string[] scopes,
        string accountId,
        CancellationToken cancellationToken = default)
    {
        var app = await GetOrCreateAppAsync(tenantId, clientId, accountId);

        try
        {
            _logger.LogInformation("Starting interactive authentication for account {AccountId}...", accountId);
            _logger.LogInformation("A browser window will open for you to sign in.");

            var authResult = await app.AcquireTokenInteractive(scopes)
                .WithPrompt(Prompt.SelectAccount)
                .ExecuteAsync(cancellationToken);

            _logger.LogInformation("✓ Interactive authentication successful for account {AccountId}", accountId);
            return authResult.AccessToken;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Authentication cancelled for account {AccountId}", accountId);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Authentication failed for account {AccountId}: {Message}", accountId, ex.Message);
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<string> AuthenticateWithDeviceCodeAsync(
        string tenantId,
        string clientId,
        string[] scopes,
        string accountId,
        Func<string, Task> deviceCodeCallback,
        CancellationToken cancellationToken = default)
    {
        var app = await GetOrCreateAppAsync(tenantId, clientId, accountId);

        try
        {
            _logger.LogInformation("Starting Device Code authentication for account {AccountId}...", accountId);

            var authResult = await app.AcquireTokenWithDeviceCode(scopes, deviceCodeResult =>
            {
                // Call the callback with the device code message for the user to display
                return deviceCodeCallback(deviceCodeResult.Message);
            })
            .ExecuteAsync(cancellationToken);

            _logger.LogInformation("✓ Device Code authentication successful for account {AccountId}", accountId);
            return authResult.AccessToken;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Device Code authentication cancelled for account {AccountId}", accountId);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Device Code authentication failed for account {AccountId}: {Message}", accountId, ex.Message);
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<string?> GetTokenSilentlyAsync(
        string tenantId,
        string clientId,
        string[] scopes,
        string accountId,
        CancellationToken cancellationToken = default)
    {
        var app = await GetOrCreateAppAsync(tenantId, clientId, accountId);

        try
        {
            var accounts = await app.GetAccountsAsync();
            if (!accounts.Any())
            {
                _logger.LogWarning("No cached account found for {AccountId}. Interactive authentication required.", accountId);
                return null;
            }

            _logger.LogDebug("Attempting silent authentication for account {AccountId}...", accountId);
            var result = await app.AcquireTokenSilent(scopes, accounts.First())
                .ExecuteAsync(cancellationToken);

            _logger.LogDebug("✓ Silent authentication successful for account {AccountId}", accountId);
            return result.AccessToken;
        }
        catch (MsalUiRequiredException)
        {
            _logger.LogWarning("Silent authentication failed for account {AccountId}. Interactive authentication required.", accountId);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during silent authentication for account {AccountId}: {Message}", accountId, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Get or create an IPublicClientApplication for a specific account
    /// </summary>
    internal Task<IPublicClientApplication> GetOrCreateAppAsync(
        string tenantId,
        string clientId,
        string accountId)
    {
        // Use account ID as cache key
        if (_apps.TryGetValue(accountId, out var existing))
        {
            return Task.FromResult(existing.App);
        }

        if (!MicrosoftTenantId.IsValid(tenantId))
            throw new ProviderOperationException($"Account '{accountId}' has an invalid tenant ID. {MicrosoftTenantId.Rule}");

        // Build MSAL application
        // Use the default redirect URI for desktop/native apps which works for both 
        // organizational (M365) and consumer (Outlook.com) accounts
        var app = PublicClientApplicationBuilder
            .Create(clientId)
            .WithAuthority($"https://login.microsoftonline.com/{tenantId}")
            .WithDefaultRedirectUri()
            .Build();

        // Set up token cache persistence (file, or Keychain on macOS)
        var storageProperties = M365TokenCacheStorage.CreateProperties(accountId);

        var cache = new M365TokenCachePersistence(accountId, _logger);
        cache.Register(app.UserTokenCache);

        _logger.LogDebug("Initialized MSAL app for account {AccountId} with cache file {CacheFile}",
            accountId, storageProperties.CacheFileName);

        _apps[accountId] = (app, cache);
        return Task.FromResult(app);
    }
}
