using Adjutant.Auth;
using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using Adjutant.HttpServer.BlazorAdmin;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Adjutant.HttpServer.Admin;

/// <summary>
/// Maps admin API endpoints for account management and device code authentication.
///
/// Every handler takes <see cref="ConsoleAccess"/> and asks it about the actor (the admin token
/// for a REST request, the console session for the Google consent) before it touches an account
/// (a test enumerates the endpoints to keep it so). An account that the actor cannot see gives
/// the same 404 as an unknown ID.
/// </summary>
public static class AdminEndpoints
{
    public static WebApplication MapAdminEndpoints(this WebApplication app)
    {
        var admin = app.MapGroup("/admin");

        // Account management (read)
        admin.MapGet("/accounts", ListAccounts);
        admin.MapGet("/accounts/{accountId}/status", GetAccountStatus);

        // Account CRUD
        admin.MapPost("/accounts", CreateAccount);
        admin.MapPut("/accounts/{accountId}", UpdateAccount);
        admin.MapDelete("/accounts/{accountId}", DeleteAccount);
        admin.MapPost("/accounts/{accountId}/logout", LogoutAccount);
        admin.MapPost("/accounts/{accountId}/admin-disable", (string accountId, HttpContext context, ConsoleAccess access,
            IAccountConfigurationService configService, ConsoleAudit audit) =>
            SetAdminDisabled(accountId, true, context, access, configService, audit));
        admin.MapPost("/accounts/{accountId}/admin-enable", (string accountId, HttpContext context, ConsoleAccess access,
            IAccountConfigurationService configService, ConsoleAudit audit) =>
            SetAdminDisabled(accountId, false, context, access, configService, audit));

        // Provider records (read only; the console manages them)
        admin.MapGet("/providers", ListProviders);

        // Device code authentication
        admin.MapPost("/auth/{accountId}/start", StartDeviceCodeAuth);
        admin.MapGet("/auth/{accountId}/status", GetAuthStatus);
        admin.MapPost("/auth/{accountId}/cancel", CancelAuth);

        // Google OAuth redirect flow
        admin.MapGet("/auth/{accountId}/google/start", StartGoogleOAuth);
        admin.MapGet("/auth/google/callback", GoogleOAuthCallback);

        return app;
    }

    /// <summary>
    /// List all configured accounts with their basic info (no secrets).
    /// </summary>
    private static async Task<IResult> ListAccounts(
        HttpContext context, ConsoleAccess access, IAccountRegistry accountRegistry, [FromServices] IAccountOwnerStatus owners)
    {
        var actor = access.Resolve(context);
        var accounts = ConsoleAccess.Visible(actor, await accountRegistry.GetAllAccountsAsync(), ConsoleAccountAccess.Metadata);
        var response = accounts.Select(a => ConsoleAccess.GetAccess(actor, a) == ConsoleAccountAccess.Full
            ? (object)new
            {
                id = a.Id,
                owner = a.Owner,
                displayName = a.DisplayName,
                provider = a.Provider,
                domains = a.Domains,
                enabled = a.Enabled,
                adminDisabled = a.AdminDisabled,
                status = AccountActivity.Describe(ConsoleAccess.Status(a, owners)),
                priority = a.Priority,
                providerId = a.ProviderId,
                permissions = DescribePermissions(a)
            }
            : DescribeMetadata(a, owners));

        return Results.Ok(new { accounts = response });
    }

    /// <summary>
    /// What an instance administrator sees of another user's account: who owns it, which
    /// provider it uses and whether it is on. Nothing about its mailbox or its sign-in.
    /// </summary>
    private static object DescribeMetadata(AccountInfo account, IAccountOwnerStatus owners) => new
    {
        id = account.Id,
        owner = account.Owner,
        provider = account.Provider,
        providerId = account.ProviderId,
        enabled = account.Enabled,
        adminDisabled = account.AdminDisabled,
        status = AccountActivity.Describe(ConsoleAccess.Status(account, owners))
    };

    private static IResult NotFound(string accountId) =>
        Results.NotFound(new { error = $"Account '{accountId}' not found." });

    private static IResult Forbidden(string message) =>
        Results.Json(new { error = message }, statusCode: StatusCodes.Status403Forbidden);

    private const string OtherUsersAccount =
        "This account belongs to another user. An administrator can disable, sign out or delete it, but not change or sign in to it.";

    /// <summary>
    /// Sets or clears the instance administrator's disable. Only an instance administrator may.
    /// </summary>
    private static async Task<IResult> SetAdminDisabled(
        string accountId, bool disabled, HttpContext context, ConsoleAccess access,
        IAccountConfigurationService configService, ConsoleAudit audit)
    {
        var actor = access.Resolve(context);
        var lookup = await access.FindAccountAsync(actor, accountId, ConsoleAccountAction.SetAdminDisabled);
        if (lookup.NotFound)
            return NotFound(accountId);
        if (lookup.Forbidden)
            return Forbidden("Only an instance administrator can disable or enable an account for its owner.");

        await configService.SetAdminDisabledAsync(lookup.Account!.Id, disabled, actor!.AuditId);
        audit.AccountAdminDisabled(actor, lookup.Account.Id, disabled);
        return Results.Ok(new { id = lookup.Account.Id, adminDisabled = disabled });
    }

    /// <summary>
    /// List the provider records. The client secret is never returned; only whether one is set.
    /// </summary>
    private static async Task<IResult> ListProviders(
        HttpContext context, ConsoleAccess access, IProviderConfigurationService providerService)
    {
        if (!ConsoleAccess.IsInstanceAdmin(access.Resolve(context)))
            return Forbidden("Only an instance administrator can read the provider records.");

        var providers = await providerService.GetAllProvidersAsync();
        var response = providers.Select(p => new
        {
            id = p.Id,
            displayName = p.DisplayName,
            type = p.Type,
            organizationId = p.OrganizationId,
            enabled = p.Enabled,
            settings = p.Settings,
            hasClientSecret = !string.IsNullOrEmpty(p.ClientSecret),
            allowedHosts = p.AllowedHosts
        });

        return Results.Ok(new { providers = response });
    }

    /// <summary>
    /// Projects an account's granted and effective permissions. "granted" is what the operator
    /// set; "effective" is that intersected with what the provider actually supports, so a
    /// client can tell a revoked grant apart from one the provider can never honour.
    /// </summary>
    private static object DescribePermissions(AccountInfo account)
    {
        var effective = AccountCapabilities.GetEffectivePermissions(account);
        return new
        {
            granted = ToDictionary(account.Permissions),
            effective = ToDictionary(effective)
        };

        static Dictionary<string, bool> ToDictionary(AccountPermissions permissions) =>
            AccountPermissions.AllPermissions.ToDictionary(
                AccountPermissions.ToPropertyName,
                permissions.IsGranted);
    }

    /// <summary>
    /// Get authentication status for a specific account.
    /// </summary>
    private static async Task<IResult> GetAccountStatus(
        string accountId,
        HttpContext context,
        ConsoleAccess access,
        IAccountRegistry accountRegistry,
        [FromServices] IAccountOwnerStatus owners,
        DeviceCodeAuthManager authManager)
    {
        var actor = access.Resolve(context);
        var lookup = ConsoleAccess.Check(actor, await accountRegistry.GetAccountAsync(accountId), ConsoleAccountAction.ViewMetadata);
        if (lookup.NotFound)
            return NotFound(accountId);

        var account = lookup.Account!;
        // Another user's account: metadata only, and never its sign-in (the device code).
        if (!ConsoleAccess.Can(actor, account, ConsoleAccountAction.View))
            return Results.Ok(DescribeMetadata(account, owners));

        var flowStatus = authManager.GetFlowStatus(account.Id);

        return Results.Ok(new
        {
            accountId = account.Id,
            owner = account.Owner,
            displayName = account.DisplayName,
            provider = account.Provider,
            enabled = account.Enabled,
            adminDisabled = account.AdminDisabled,
            status = AccountActivity.Describe(ConsoleAccess.Status(account, owners)),
            permissions = DescribePermissions(account),
            authFlow = flowStatus.Status != "not_found" ? flowStatus : null
        });
    }

    /// <summary>
    /// Create a new account in the config file.
    /// </summary>
    private static async Task<IResult> CreateAccount(
        CreateAccountRequest request,
        HttpContext context,
        ConsoleAccess access,
        IAccountConfigurationService configService,
        IProviderConfigurationService providerService)
    {
        var actor = access.Resolve(context);
        if (actor is null)
            return Results.Unauthorized();

        // Validate ID
        var (idValid, idError) = AccountValidation.ValidateAccountId(request.Id);
        if (!idValid)
            return Results.BadRequest(new { error = idError });

        // Validate provider
        var (provValid, provError) = AccountValidation.ValidateProvider(request.Provider);
        if (!provValid)
            return Results.BadRequest(new { error = provError });

        var account = new AccountInfo
        {
            Id = request.Id,
            // The admin token has no address, so its accounts are in the legacy shared scope.
            Owner = ConsoleAccess.OwnerForNewAccount(actor),
            DisplayName = request.DisplayName,
            Provider = request.Provider,
            ProviderId = string.IsNullOrWhiteSpace(request.ProviderId) ? null : request.ProviderId.Trim(),
            Domains = request.Domains,
            Enabled = request.Enabled,
            Priority = request.Priority,
            Permissions = request.Permissions ?? AccountPermissions.All,
            ProviderConfig = request.ProviderConfig
        };

        // Validate provider config (merged with the provider record, when the account names one)
        var providerRecord = account.ProviderId is null ? null : await providerService.GetProviderAsync(account.ProviderId);
        var (cfgValid, cfgError) = AccountValidation.ValidateAccountWithProvider(account, providerRecord);
        if (!cfgValid)
            return Results.BadRequest(new { error = cfgError });
        if (ConsoleAccess.CheckAccountSettings(actor, account, providerRecord) is { } settingsError)
            return Forbidden(settingsError);

        try
        {
            await configService.AddAccountAsync(account);
            return Results.Created($"/admin/accounts/{account.Id}/status", new
            {
                id = account.Id,
                displayName = account.DisplayName,
                provider = account.Provider,
                domains = account.Domains,
                enabled = account.Enabled,
                priority = account.Priority,
                providerId = account.ProviderId,
                permissions = DescribePermissions(account)
            });
        }
        catch (ProviderValidationException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("already exists"))
        {
            return Results.Conflict(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Update an existing account in the config file.
    /// </summary>
    private static async Task<IResult> UpdateAccount(
        string accountId,
        UpdateAccountRequest request,
        HttpContext context,
        ConsoleAccess access,
        IAccountConfigurationService configService,
        IProviderConfigurationService providerService)
    {
        // Look up existing account to get its provider (provider is immutable)
        var actor = access.Resolve(context);
        var lookup = await access.FindAccountAsync(actor, accountId, ConsoleAccountAction.Edit);
        if (lookup.NotFound)
            return NotFound(accountId);
        if (lookup.Forbidden)
            return Forbidden(OtherUsersAccount);
        var existing = lookup.Account!;

        // Null keeps the current provider record; an empty string removes the link.
        var providerId = request.ProviderId is null
            ? existing.ProviderId
            : string.IsNullOrWhiteSpace(request.ProviderId) ? null : request.ProviderId.Trim();

        var updated = new AccountInfo
        {
            Id = existing.Id,
            Owner = existing.Owner,
            OrganizationId = existing.OrganizationId,
            DisplayName = request.DisplayName,
            Provider = existing.Provider, // immutable
            ProviderId = providerId,
            Domains = request.Domains,
            Enabled = request.Enabled,
            Priority = request.Priority,
            Permissions = request.Permissions ?? existing.Permissions,
            ProviderConfig = request.ProviderConfig
        };

        // Validate provider config against the existing provider (and its record, when it has one)
        var providerRecord = updated.ProviderId is null ? null : await providerService.GetProviderAsync(updated.ProviderId);
        var keepsRecord = string.Equals(existing.ProviderId, updated.ProviderId, StringComparison.OrdinalIgnoreCase);
        var (cfgValid, cfgError) = AccountValidation.ValidateAccountWithProvider(
            updated, providerRecord, allowDisabled: keepsRecord);
        if (!cfgValid)
            return Results.BadRequest(new { error = cfgError });
        if (ConsoleAccess.CheckAccountSettings(actor, updated, providerRecord, keepsDisabledRecord: keepsRecord) is { } settingsError)
            return Forbidden(settingsError);

        try
        {
            await configService.UpdateAccountAsync(updated);
            return Results.Ok(new
            {
                id = updated.Id,
                displayName = updated.DisplayName,
                provider = updated.Provider,
                domains = updated.Domains,
                enabled = updated.Enabled,
                priority = updated.Priority,
                providerId = updated.ProviderId,
                permissions = DescribePermissions(updated)
            });
        }
        catch (ProviderValidationException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found"))
        {
            return Results.NotFound(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Remove an account from the config file. Optionally clear credentials.
    /// </summary>
    private static async Task<IResult> DeleteAccount(
        string accountId,
        HttpContext context,
        ConsoleAccess access,
        IAccountConfigurationService configService,
        ConsoleAudit audit,
        bool logout = false)
    {
        var actor = access.Resolve(context);
        var lookup = await access.FindAccountAsync(actor, accountId, ConsoleAccountAction.Delete);
        if (lookup.NotFound || lookup.Forbidden)
            return NotFound(accountId);

        try
        {
            await configService.RemoveAccountAsync(lookup.Account!.Id, clearCredentials: logout);
            if (!actor!.Owns(lookup.Account))
                audit.AccountDeleted(actor, lookup.Account.Id);
            return Results.NoContent();
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found"))
        {
            return Results.NotFound(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Clear cached credentials for an account without removing it from config.
    /// </summary>
    private static async Task<IResult> LogoutAccount(
        string accountId,
        HttpContext context,
        ConsoleAccess access,
        IAccountConfigurationService configService,
        ConsoleAudit audit)
    {
        var actor = access.Resolve(context);
        var lookup = await access.FindAccountAsync(actor, accountId, ConsoleAccountAction.Logout);
        if (lookup.NotFound || lookup.Forbidden)
            return NotFound(accountId);

        var account = lookup.Account!;
        await configService.ClearCredentialsAsync(account.Id, account.Provider);
        if (!actor!.Owns(account))
            audit.AccountLoggedOut(actor, account.Id);
        return Results.Ok(new { message = $"Credentials cleared for account '{account.Id}'." });
    }

    /// <summary>
    /// Checks that the actor may start, poll or cancel a sign-in of the account: only its owner
    /// (or, for a legacy account, an instance administrator). Null when allowed.
    /// </summary>
    private static async Task<IResult?> CheckSignInAsync(string accountId, HttpContext context, ConsoleAccess access)
    {
        var lookup = await access.FindAccountAsync(access.Resolve(context), accountId, ConsoleAccountAction.SignIn);
        if (lookup.NotFound)
            return NotFound(accountId);
        return lookup.Forbidden ? Forbidden(OtherUsersAccount) : null;
    }

    /// <summary>
    /// Start a device code authentication flow for the specified account.
    /// Returns the device code and verification URL for the user to complete authentication.
    /// </summary>
    private static async Task<IResult> StartDeviceCodeAuth(
        string accountId,
        HttpContext context,
        ConsoleAccess access,
        DeviceCodeAuthManager authManager,
        CancellationToken cancellationToken)
    {
        if (await CheckSignInAsync(accountId, context, access) is { } denied)
            return denied;

        try
        {
            var response = await authManager.StartDeviceCodeFlowAsync(accountId, cancellationToken);
            return Results.Ok(response);
        }
        catch (ArgumentException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }
        catch (NotSupportedException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (TimeoutException)
        {
            return Results.StatusCode(504);
        }
        catch (Exception ex)
        {
            return Results.Problem(
                detail: ex.Message,
                title: "Failed to start device code flow",
                statusCode: 500);
        }
    }

    /// <summary>
    /// Get the status of a pending device code authentication flow.
    /// </summary>
    private static async Task<IResult> GetAuthStatus(
        string accountId, HttpContext context, ConsoleAccess access, DeviceCodeAuthManager authManager)
    {
        // The status carries the device code, so it is for the one who may sign in.
        if (await CheckSignInAsync(accountId, context, access) is { } denied)
            return denied;

        var status = authManager.GetFlowStatus(accountId);
        return Results.Ok(status);
    }

    /// <summary>
    /// Cancel a pending device code authentication flow.
    /// </summary>
    private static async Task<IResult> CancelAuth(
        string accountId, HttpContext context, ConsoleAccess access, DeviceCodeAuthManager authManager)
    {
        if (await CheckSignInAsync(accountId, context, access) is { } denied)
            return denied;

        var cancelled = authManager.CancelFlow(accountId);
        if (cancelled)
        {
            return Results.Ok(new { message = $"Authentication flow for '{accountId}' has been cancelled." });
        }
        return Results.NotFound(new { error = $"No pending authentication flow found for '{accountId}'." });
    }

    /// <summary>
    /// Start a Google OAuth redirect flow. Redirects the user to Google's consent screen.
    /// </summary>
    private static async Task<IResult> StartGoogleOAuth(
        string accountId,
        HttpContext httpContext,
        ConsoleAccess access,
        IAccountRegistry accountRegistry,
        GoogleOAuthManager oauthManager,
        IOptions<AdjutantConfiguration> config)
    {
        // Reached from the console with the session cookie, so the actor is the signed-in user.
        // An administrator must not start a sign-in for another user's account: that could bind
        // the administrator's own mailbox to it.
        var actor = access.Resolve(httpContext);
        var lookup = ConsoleAccess.Check(actor, await accountRegistry.GetAccountAsync(accountId), ConsoleAccountAction.SignIn);
        if (lookup.NotFound)
            return NotFound(accountId);
        if (lookup.Forbidden)
            return Forbidden(OtherUsersAccount);
        var account = lookup.Account!;

        if (!account.ProviderConfig.TryGetValue("clientId", out var clientId) ||
            !account.ProviderConfig.TryGetValue("clientSecret", out var clientSecret))
        {
            return Results.BadRequest(new { error = "Account is missing clientId or clientSecret in configuration." });
        }

        // Build the callback redirect URI from the current request
        var redirectUri = BuildRedirectUri(httpContext.Request, "/admin/auth/google/callback", config.Value);

        var authUrl = oauthManager.GetAuthorizationUrl(account.Id, clientId, clientSecret, redirectUri, actor!);
        return Results.Redirect(authUrl);
    }

    /// <summary>
    /// Handle Google OAuth callback. Exchanges the authorization code for tokens and redirects to the auth UI page.
    /// </summary>
    private static async Task<IResult> GoogleOAuthCallback(
        HttpContext httpContext,
        ConsoleAccess access,
        IAccountRegistry accountRegistry,
        GoogleOAuthManager oauthManager,
        IOptions<AdjutantConfiguration> config,
        CancellationToken cancellationToken)
    {
        var query = httpContext.Request.Query;
        var code = query["code"].FirstOrDefault();
        var state = query["state"].FirstOrDefault();
        var error = query["error"].FirstOrDefault();

        if (!string.IsNullOrEmpty(error))
        {
            return Results.Redirect($"/admin/ui?googleAuth=failed&error={Uri.EscapeDataString(error)}");
        }

        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(state))
        {
            return Results.Redirect("/admin/ui?googleAuth=failed&error=Missing+code+or+state+parameter");
        }

        // The callback carries no admin credential of its own (it is exempt from the admin
        // middleware). The browser that comes back must be the session that started the consent:
        // else someone could send the consent link to another person, and that person's Google
        // sign-in would land on the sender's account. Then check again that this session may
        // still sign in to the account.
        var pending = oauthManager.FindPending(state);
        if (pending is null ||
            !IsSameConsoleSession(access.Resolve(httpContext.User), pending) ||
            await accountRegistry.GetAccountAsync(pending.AccountId) is not { } target ||
            !ConsoleAccess.Can(access.Resolve(httpContext.User), target, ConsoleAccountAction.SignIn))
        {
            oauthManager.Discard(state);
            return Results.Redirect("/admin/ui?googleAuth=failed&error=" +
                Uri.EscapeDataString("Finish the Google sign-in in the same browser and console session that started it."));
        }

        try
        {
            var redirectUri = BuildRedirectUri(httpContext.Request, "/admin/auth/google/callback", config.Value);

            var accountId = await oauthManager.ExchangeCodeAsync(state, code, redirectUri, cancellationToken);
            return Results.Redirect($"/admin/ui/auth/{accountId}?googleAuth=success");
        }
        catch (Exception ex)
        {
            return Results.Redirect($"/admin/ui?googleAuth=failed&error={Uri.EscapeDataString(ex.Message)}");
        }
    }

    /// <summary>
    /// True when <paramref name="current"/> is the console session that started the consent: the
    /// same signed-in address, or a token session for a consent that a token session started.
    /// </summary>
    internal static bool IsSameConsoleSession(ConsoleActor? current, PendingGoogleSignIn pending) =>
        current is not null &&
        (pending.StartedByToken
            ? current.IsTokenSession
            : !current.IsTokenSession && current.Email is not null &&
              string.Equals(current.Email, pending.StartedBy, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Build a redirect URI. Priority:
    /// 1. ExternalBaseUrl from configuration (handles TLS-terminating proxies like Tailscale)
    /// 2. X-Forwarded-Proto/Host headers (standard reverse proxy)
    /// 3. Request scheme/host (direct access)
    /// </summary>
    private static string BuildRedirectUri(HttpRequest request, string path, AdjutantConfiguration config)
    {
        if (!string.IsNullOrEmpty(config.ExternalBaseUrl))
        {
            return $"{config.ExternalBaseUrl.TrimEnd('/')}{path}";
        }

        var scheme = request.Headers["X-Forwarded-Proto"].FirstOrDefault() ?? request.Scheme;
        var host = request.Headers["X-Forwarded-Host"].FirstOrDefault() ?? request.Host.Host;

        return $"{scheme}://{host}{path}";
    }
}
