using System.Security.Claims;
using Adjutant.Auth;
using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Security;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Options;

namespace Adjutant.HttpServer.BlazorAdmin;

/// <summary>
/// The person or token that does something in the console or the admin API.
/// </summary>
/// <param name="Email">The normalized sign-in address, or null for the admin token.</param>
/// <param name="Role">The role read from the user store when the actor was resolved.</param>
/// <param name="IsTokenSession">True for the admin token (a console token session or the REST API).</param>
public sealed record ConsoleActor(string? Email, UserRole Role, bool IsTokenSession)
{
    /// <summary>The admin token: always the instance administrator, with no identity and no accounts of its own.</summary>
    public static ConsoleActor TokenAdmin { get; } = new(null, UserRole.InstanceAdmin, true);

    public bool IsInstanceAdmin => Role == UserRole.InstanceAdmin;

    public string OrganizationId => AccountInfo.DefaultOrganizationId;

    /// <summary>The ID that audit logs use for this actor. Never an email address.</summary>
    public string AuditId => IsTokenSession ? UserAuditId.AdminToken : UserAuditId.For(Email);

    /// <summary>True when the actor owns the account.</summary>
    public bool Owns(AccountInfo account) =>
        Email is not null &&
        string.Equals(account.Owner, Email, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(account.OrganizationId, OrganizationId, StringComparison.Ordinal);
}

/// <summary>How much of an account an actor can see and do.</summary>
public enum ConsoleAccountAccess
{
    /// <summary>The account is invisible: the same result as for an unknown ID.</summary>
    None,

    /// <summary>
    /// An instance administrator and another user's account: ID, owner, provider, enabled and
    /// sign-in status, plus admin-disable, force logout and delete. Never edit, never sign in,
    /// never the tokens or device codes.
    /// </summary>
    Metadata,

    /// <summary>Own accounts, and for an instance administrator the legacy accounts (no owner).</summary>
    Full
}

/// <summary>Something that an actor does with one account.</summary>
public enum ConsoleAccountAction
{
    ViewMetadata,
    View,
    Edit,

    /// <summary>Start, poll or cancel a sign-in (device code or Google consent).</summary>
    SignIn,

    /// <summary>Clear the account's cached tokens.</summary>
    Logout,
    Delete,

    /// <summary>Set or clear <see cref="AccountInfo.AdminDisabled"/>.</summary>
    SetAdminDisabled,

    /// <summary>Give a legacy account (no owner) to a user.</summary>
    AssignOwner
}

/// <summary>The result of <see cref="ConsoleAccess.FindAccountAsync"/>.</summary>
/// <param name="Account">The account, or null when it does not exist or the actor cannot see it.</param>
/// <param name="Allowed">True when the actor may do the action.</param>
public sealed record ConsoleAccountLookup(AccountInfo? Account, bool Allowed)
{
    /// <summary>True when the account does not exist or is invisible to the actor. Show "not found".</summary>
    public bool NotFound => Account is null;

    /// <summary>True when the actor can see the account but not do the action.</summary>
    public bool Forbidden => Account is not null && !Allowed;
}

/// <summary>
/// The one place that makes every console decision, for the Blazor pages and the
/// <c>/admin/*</c> endpoints, as <c>ToolGuard</c> does for MCP. Admin roles are control plane
/// only: an instance administrator sees and controls another user's account as metadata, and
/// never edits it, signs in to it, or sees its tokens or device codes.
///
/// The role and the enabled state are read from the user store on every call, so a demotion or
/// a disable takes effect at once, before the session itself is revalidated.
/// </summary>
public sealed class ConsoleAccess(
    IAdminUserStore users,
    IOptionsMonitor<AdminAuthConfiguration> adminAuth,
    IAccountConfigurationService accounts)
{
    /// <summary>
    /// The <see cref="HttpContext.Items"/> key that <c>AdminAuthMiddleware</c> sets when a REST
    /// request presented the admin token.
    /// </summary>
    public const string AdminTokenRequestItem = "adjutant:admin-token-request";

    /// <summary>The actor of a console session, or null when the session gives no console access now.</summary>
    public ConsoleActor? Resolve(ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true)
            return null;

        // The token session's own validity (token login allowed, same token) is checked on every
        // request by the cookie validation and on the circuit by the revalidation.
        if (user.FindFirst(AdminOidc.ProviderClaimType)?.Value == AdminSessionPolicy.TokenProvider)
            return ConsoleActor.TokenAdmin;

        return ResolveEmail(user.FindFirst(ClaimTypes.Email)?.Value);
    }

    /// <summary>
    /// The actor of the Blazor circuit's session. Pages call this before each action, so the
    /// role and the enabled state are always the live ones.
    /// </summary>
    public async Task<ConsoleActor?> ResolveAsync(AuthenticationStateProvider state) =>
        Resolve((await state.GetAuthenticationStateAsync()).User);

    /// <summary>
    /// The actor of an HTTP request: the admin token for a REST request that presented it (see
    /// <see cref="AdminTokenRequestItem"/>), else the console session.
    /// </summary>
    public ConsoleActor? Resolve(HttpContext context) =>
        context.Items.ContainsKey(AdminTokenRequestItem) ? ConsoleActor.TokenAdmin : Resolve(context.User);

    /// <summary>
    /// The actor for a sign-in address as the store holds it now, or null when the address is
    /// not on the allow-list or is disabled. Used where only a stored address is at hand (the
    /// end of a Google consent).
    /// </summary>
    public ConsoleActor? ResolveEmail(string? email)
    {
        var normalized = AdminEmailAllowList.Normalize(email);
        if (normalized is null ||
            !AdminEmailAllowList.IsAllowed(normalized, adminAuth.CurrentValue.AllowedEmails) ||
            !users.IsEnabled(normalized))
            return null;

        return new ConsoleActor(normalized, users.GetRole(normalized), IsTokenSession: false);
    }

    /// <summary>
    /// Why the account cannot be used by MCP tools, as the console and the admin API show it.
    /// <paramref name="account"/> should come from the registry, which knows whether its provider
    /// record is usable; the owner's state is read here, live, because the registry does not
    /// know it (only the MCP view of the registry does).
    /// </summary>
    public static AccountInactiveReason Status(AccountInfo account, IAccountOwnerStatus owners) =>
        AccountActivity.Check(account,
            account.OwnerDisabled ||
            (account.Owner is { } owner && !owners.IsOwnerEnabled(owner, account.OrganizationId)));

    /// <summary>True when the actor can manage users, providers, settings and see all accounts.</summary>
    public static bool IsInstanceAdmin(ConsoleActor? actor) => actor?.IsInstanceAdmin == true;

    public static ConsoleAccountAccess GetAccess(ConsoleActor? actor, AccountInfo account)
    {
        if (actor is null || !string.Equals(account.OrganizationId, actor.OrganizationId, StringComparison.Ordinal))
            return ConsoleAccountAccess.None;
        if (actor.Owns(account))
            return ConsoleAccountAccess.Full;
        if (!actor.IsInstanceAdmin)
            return ConsoleAccountAccess.None;
        return account.Owner is null ? ConsoleAccountAccess.Full : ConsoleAccountAccess.Metadata;
    }

    /// <summary>True when the actor may do <paramref name="action"/> with the account.</summary>
    public static bool Can(ConsoleActor? actor, AccountInfo account, ConsoleAccountAction action)
    {
        var access = GetAccess(actor, account);
        return action switch
        {
            // Only an instance administrator can set or clear an administrator's disable, also
            // on an account they own, so the owner can never undo it.
            ConsoleAccountAction.SetAdminDisabled => access != ConsoleAccountAccess.None && actor!.IsInstanceAdmin,
            // Owned accounts are never given to someone else.
            ConsoleAccountAction.AssignOwner => access == ConsoleAccountAccess.Full && actor!.IsInstanceAdmin && account.Owner is null,
            ConsoleAccountAction.ViewMetadata or ConsoleAccountAction.Logout or ConsoleAccountAction.Delete =>
                access != ConsoleAccountAccess.None,
            ConsoleAccountAction.View or ConsoleAccountAction.Edit or ConsoleAccountAction.SignIn =>
                access == ConsoleAccountAccess.Full,
            _ => false
        };
    }

    /// <summary>
    /// Reads the account from the config file and checks the action. An account that the actor
    /// cannot see gives the same result as an unknown ID.
    /// </summary>
    public async Task<ConsoleAccountLookup> FindAccountAsync(
        ConsoleActor? actor, string? accountId, ConsoleAccountAction action, CancellationToken ct = default)
    {
        if (actor is null || string.IsNullOrWhiteSpace(accountId))
            return new ConsoleAccountLookup(null, false);

        var account = await accounts.GetAccountFromConfigAsync(accountId, ct);
        return Check(actor, account, action);
    }

    /// <summary><see cref="FindAccountAsync"/> for an account already at hand (for example from the registry).</summary>
    public static ConsoleAccountLookup Check(ConsoleActor? actor, AccountInfo? account, ConsoleAccountAction action)
    {
        if (account is null || GetAccess(actor, account) == ConsoleAccountAccess.None)
            return new ConsoleAccountLookup(null, false);
        return new ConsoleAccountLookup(account, Can(actor, account, action));
    }

    /// <summary>The accounts that the actor can see with at least <paramref name="minimum"/> access.</summary>
    public static IEnumerable<AccountInfo> Visible(
        ConsoleActor? actor, IEnumerable<AccountInfo> all, ConsoleAccountAccess minimum = ConsoleAccountAccess.Full) =>
        all.Where(account => GetAccess(actor, account) is var access && access != ConsoleAccountAccess.None && access >= minimum);

    /// <summary>
    /// Why the actor may not save the account with these settings, or null when it may. A
    /// member must use an enabled provider record (no provider settings of their own), and a
    /// JSON account of a member must read OneDrive: a local file path is for the instance
    /// administrator only, also on update.
    /// </summary>
    /// <param name="account">The account as it will be stored.</param>
    /// <param name="record">The record that <see cref="AccountInfo.ProviderId"/> names, or null.</param>
    /// <param name="keepsDisabledRecord">
    /// True on update when the account keeps the record it already had: a record that an
    /// administrator disabled later does not stop the owner from saving other changes.
    /// </param>
    public static string? CheckAccountSettings(
        ConsoleActor? actor, AccountInfo account, ProviderDefinition? record, bool keepsDisabledRecord = false)
    {
        if (actor is null)
            return "You are not signed in.";
        if (actor.IsInstanceAdmin)
            return null;

        var link = EffectiveProviderConfig.CheckLink(account, record);
        if (link is not (ProviderLinkStatus.Ok or ProviderLinkStatus.Disabled) ||
            (link == ProviderLinkStatus.Disabled && !keepsDisabledRecord))
            return "Choose a provider that an administrator set up. Only an instance administrator can enter provider settings.";

        if (ProviderTypes.AreSame(account.Provider, ProviderTypes.Json) && UsesLocalFile(account, record!))
            return "Only an instance administrator can use local JSON files. Use the OneDrive source.";

        return null;
    }

    /// <summary>
    /// True when the JSON account, merged with its record, reads a local file: its source is not
    /// <c>onedrive</c> (local is the default), or it names a local file path.
    /// </summary>
    public static bool UsesLocalFile(AccountInfo account, ProviderDefinition record)
    {
        var merged = EffectiveProviderConfig.Merge(account.ProviderConfig, record, out _);
        var source = merged.GetValueOrDefault("source", "local");
        return !source.Equals("onedrive", StringComparison.OrdinalIgnoreCase) ||
               new[] { "filePath", "contactsFilePath", "emailsFilePath" }.Any(key =>
                   merged.TryGetValue(key, out var path) && !string.IsNullOrWhiteSpace(path));
    }

    /// <summary>
    /// Why a legacy account cannot go to a member, or null when it can. The new owner edits the
    /// account, so the account must use an enabled provider record (no provider settings of its
    /// own) and must not read a local JSON file. The owner must not get server paths or
    /// provider settings that only the instance administrator may see.
    /// </summary>
    /// <param name="account">The legacy account.</param>
    /// <param name="record">The record that <see cref="AccountInfo.ProviderId"/> names, or null.</param>
    public static string? WhyOwnerCannotBeAssigned(AccountInfo account, ProviderDefinition? record)
    {
        if (EffectiveProviderConfig.CheckLink(account, record) != ProviderLinkStatus.Ok)
            return "Link the account to an enabled provider record first. If there is none for its type, add one on Providers. " +
                   "Then open the account's edit page and choose it.";
        if (ProviderTypes.AreSame(account.Provider, ProviderTypes.Json) && UsesLocalFile(account, record!))
            return "This account reads a local JSON file. Only an instance administrator can use local files, so it cannot go to a user.";
        return null;
    }

    /// <summary>
    /// True when the actor may become the owner of the key: an instance administrator with an
    /// address of their own, and an active key without an owner. An administrator can never give a
    /// key to somebody else, because whoever has its secret would then reach that user's accounts.
    /// </summary>
    public static bool CanClaimKey(ConsoleActor? actor, McpApiKey key) =>
        actor is { IsInstanceAdmin: true, Email: not null } && key is { Owner: null, IsActive: true } &&
        string.Equals(key.OrganizationId, actor.OrganizationId, StringComparison.Ordinal);

    /// <summary>
    /// The keys that stop reaching the account when it gets an owner: those without an owner whose
    /// scope includes it.
    /// </summary>
    public static IEnumerable<McpApiKey> KeysThatLoseAccount(IEnumerable<McpApiKey> keysWithoutOwner, string accountId) =>
        keysWithoutOwner.Where(key => key.AllowedAccounts is not { Count: > 0 } ids ||
                                      ids.Contains(accountId, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The owner of an account that the actor creates: the actor's own address. The admin token
    /// has no address, so it creates accounts in the legacy shared scope.
    /// </summary>
    public static string? OwnerForNewAccount(ConsoleActor actor) => actor.Email;
}
