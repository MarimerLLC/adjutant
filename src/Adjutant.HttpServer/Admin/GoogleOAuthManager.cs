using System.Collections.Concurrent;
using Adjutant.Core.Configuration;
using Adjutant.Core.Services;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Requests;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Util.Store;

namespace Adjutant.HttpServer.Admin;

/// <summary>
/// Manages server-side Google OAuth authorization code flow for the admin UI.
/// Handles generating consent URLs, exchanging authorization codes for tokens,
/// and storing tokens using the same FileDataStore paths as the CLI.
/// </summary>
public class GoogleOAuthManager : IPendingSignInCanceller
{
    private readonly ILogger<GoogleOAuthManager> _logger;
    private readonly ConcurrentDictionary<string, PendingOAuthState> _pendingStates = new();

    // Bumped each time an account's sign-ins are cancelled. A code exchange that started before
    // the bump does not store its tokens.
    private readonly ConcurrentDictionary<string, int> _cancellations = new(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] Scopes = Adjutant.Core.Constants.GoogleScopes.Default;

    public GoogleOAuthManager(ILogger<GoogleOAuthManager> logger, IAccountRegistry accountRegistry)
    {
        _logger = logger;
        // A consent started for a removed or reconfigured account must not store tokens for
        // whatever account uses the ID next.
        accountRegistry.OnAccountChanged(CancelPendingSignIns);
    }

    /// <inheritdoc/>
    public void CancelPendingSignIns(string accountId)
    {
        _cancellations.AddOrUpdate(accountId, 1, (_, count) => count + 1);
        foreach (var (state, pending) in _pendingStates)
        {
            if (string.Equals(pending.AccountId, accountId, StringComparison.OrdinalIgnoreCase))
                _pendingStates.TryRemove(state, out _);
        }
    }

    /// <summary>
    /// Generate a Google OAuth consent URL and store the state token for later validation.
    /// </summary>
    /// <param name="startedBy">The console actor who starts the consent. The callback checks
    /// again that this actor may still sign in to the account.</param>
    public string GetAuthorizationUrl(
        string accountId, string clientId, string clientSecret, string redirectUri,
        Adjutant.HttpServer.BlazorAdmin.ConsoleActor startedBy)
    {
        var flow = CreateFlow(clientId, clientSecret);

        var state = Guid.NewGuid().ToString("N");
        _pendingStates[state] = new PendingOAuthState
        {
            AccountId = accountId,
            Generation = _cancellations.GetValueOrDefault(accountId),
            ClientId = clientId,
            ClientSecret = clientSecret,
            StartedBy = startedBy.Email,
            StartedByToken = startedBy.IsTokenSession,
            CreatedAt = DateTimeOffset.UtcNow
        };

        // Clean up expired states (older than 10 minutes)
        CleanupExpiredStates();

        var authUrl = (GoogleAuthorizationCodeRequestUrl)flow.CreateAuthorizationCodeRequest(redirectUri);
        authUrl.State = state;
        authUrl.Scope = string.Join(" ", Scopes);
        // Request offline access so Google returns a refresh token
        authUrl.AccessType = "offline";
        // Force consent to ensure Google always returns a refresh token
        authUrl.Prompt = "consent";

        return authUrl.Build().AbsoluteUri;
    }

    /// <summary>
    /// Finds who started the consent of a state token, without using the token. Null when the
    /// state is unknown or expired.
    /// </summary>
    public PendingGoogleSignIn? FindPending(string state) =>
        _pendingStates.TryGetValue(state, out var pending)
            ? new PendingGoogleSignIn(pending.AccountId, pending.StartedBy, pending.StartedByToken)
            : null;

    /// <summary>
    /// Removes a state token so that nobody can use it.
    /// </summary>
    public void Discard(string state) => _pendingStates.TryRemove(state, out _);

    /// <summary>
    /// Exchange an authorization code for tokens and store them.
    /// </summary>
    public async Task<string> ExchangeCodeAsync(string state, string code, string redirectUri, CancellationToken cancellationToken)
    {
        if (!_pendingStates.TryRemove(state, out var pending))
        {
            throw new InvalidOperationException("Invalid or expired OAuth state parameter.");
        }

        // Check expiry (10 minutes)
        if (DateTimeOffset.UtcNow - pending.CreatedAt > TimeSpan.FromMinutes(10))
        {
            throw new InvalidOperationException("OAuth state has expired. Please try again.");
        }

        var flow = CreateFlow(pending.ClientId, pending.ClientSecret);

        _logger.LogInformation("Exchanging authorization code for tokens for account {AccountId}", pending.AccountId);

        var tokenResponse = await flow.ExchangeCodeForTokenAsync(
            "user",
            code,
            redirectUri,
            cancellationToken);

        if (WasCancelled(pending))
            throw SignInCancelled();

        // Store the token using FileDataStore at the same path the CLI uses.
        // FileDataStore names files as "{TypeFullName}-{key}", so key "user" produces
        // "Google.Apis.Auth.OAuth2.Responses.TokenResponse-user" — matching the CLI.
        var credPath = ConfigurationPaths.GetGoogleCredentialsDirectory(pending.AccountId);
        var dataStore = new FileDataStore(credPath, true);
        await dataStore.StoreAsync("user", tokenResponse);

        // A cancel can land between the check above and the write. Credentials are always deleted
        // after the cancel, so either that delete runs after this write, or this check sees the
        // cancel and takes the token back out.
        if (WasCancelled(pending))
        {
            await dataStore.DeleteAsync<TokenResponse>("user");
            throw SignInCancelled();
        }

        _logger.LogInformation("Google OAuth tokens stored for account {AccountId}", pending.AccountId);
        return pending.AccountId;
    }

    private bool WasCancelled(PendingOAuthState pending) =>
        _cancellations.GetValueOrDefault(pending.AccountId) != pending.Generation;

    private static InvalidOperationException SignInCancelled() =>
        new("The account was removed, changed or signed out while you were signing in. Start the sign-in again.");

    private static GoogleAuthorizationCodeFlow CreateFlow(string clientId, string clientSecret)
    {
        return new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
        {
            ClientSecrets = new ClientSecrets
            {
                ClientId = clientId,
                ClientSecret = clientSecret
            },
            Scopes = Scopes
        });
    }

    private void CleanupExpiredStates()
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-10);
        foreach (var kvp in _pendingStates)
        {
            if (kvp.Value.CreatedAt < cutoff)
            {
                _pendingStates.TryRemove(kvp.Key, out _);
            }
        }
    }

    private class PendingOAuthState
    {
        public required string AccountId { get; init; }
        public int Generation { get; init; }
        public required string ClientId { get; init; }
        public required string ClientSecret { get; init; }
        public string? StartedBy { get; init; }
        public bool StartedByToken { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
    }
}

/// <summary>
/// The account of a pending Google consent and the console actor who started it.
/// </summary>
public sealed record PendingGoogleSignIn(string AccountId, string? StartedBy, bool StartedByToken);
