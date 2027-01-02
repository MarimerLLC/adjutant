using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace Adjutant.Core.Tools;

/// <summary>
/// Validation helpers that throw <see cref="McpException"/> so input errors surface
/// as MCP protocol errors (isError=true) rather than success payloads with an embedded
/// error field.
/// </summary>
internal static class ToolGuard
{
    public static void RequireNonEmpty(string? value, string paramName)
    {
        if (string.IsNullOrEmpty(value))
            throw new McpException($"{paramName} is required");
    }

    /// <summary>
    /// Checks a <c>recurrence</c> argument before any provider call, so a bad RRULE is an input
    /// error that names the problem.
    /// </summary>
    public static void RequireValidRecurrence(string? recurrence)
    {
        try
        {
            Providers.RecurrenceRule.Parse(recurrence);
        }
        catch (ProviderOperationException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    /// <summary>
    /// Strips a CDATA wrapper from content. LLMs sometimes wrap HTML content in XML CDATA
    /// sections, which are not valid HTML.
    /// </summary>
    public static string? StripCdataWrapper(string? content)
    {
        if (string.IsNullOrEmpty(content))
            return content;

        var trimmed = content.Trim();
        if (trimmed.StartsWith("<![CDATA[", StringComparison.OrdinalIgnoreCase) &&
            trimmed.EndsWith("]]>", StringComparison.Ordinal))
        {
            return trimmed[9..^3]; // Remove "<![CDATA[" (9 chars) and "]]>" (3 chars)
        }

        return content;
    }

    /// <summary>
    /// Resolves an explicitly named account. An inactive account (see <see cref="AccountActivity"/>)
    /// is refused: the registry still returns it (the admin console needs it), but no tool may use
    /// it. An account that the caller cannot reach was already turned into "not found" by the
    /// registry, so these messages are only ever shown to a caller who can see the account.
    /// </summary>
    public static async Task<AccountInfo> RequireAccountAsync(IAccountRegistry registry, string accountId)
    {
        var account = await registry.GetAccountAsync(accountId);
        if (account == null)
            throw new McpException($"Account '{accountId}' not found");
        if (DescribeInactiveAccount(account) is { } inactive)
            throw new McpException(inactive);
        return account;
    }

    /// <summary>
    /// Why a disabled account can't be used, for a tool error or a bulk tool's per-item <c>error</c>.
    /// </summary>
    public static string DescribeDisabledAccount(string accountId) =>
        $"Account '{accountId}' is disabled. Re-enable it in the admin console (HTTP server) or the " +
        "configuration file, or use another account from list_accounts.";

    /// <summary>
    /// Why the account can't be used, or null when it is active. Each reason has its own text,
    /// so the caller can tell the user who can fix it.
    /// </summary>
    public static string? DescribeInactiveAccount(AccountInfo account) => AccountActivity.Check(account) switch
    {
        AccountInactiveReason.Active => null,
        AccountInactiveReason.AdminDisabled =>
            $"Account '{account.Id}' was disabled by an administrator of this server. Only an administrator " +
            "can enable it again. Use another account from list_accounts.",
        AccountInactiveReason.OwnerDisabled =>
            $"Account '{account.Id}' cannot be used because an administrator disabled its owner.",
        AccountInactiveReason.ProviderUnavailable =>
            $"Account '{account.Id}' cannot be used because its provider is unavailable (the provider record " +
            "is missing, disabled or does not fit the account). Ask an administrator to fix the provider on " +
            "the Providers page of the admin console.",
        AccountInactiveReason.ProviderChanged =>
            $"Account '{account.Id}' is paused because an administrator changed the settings of its provider. " +
            "Its owner must review and confirm the change on the My accounts page of the admin console.",
        _ => DescribeDisabledAccount(account.Id)
    };

    internal static async Task<Dictionary<string, (AccountInfo? Account, string? Error)>> ResolveBulkAccountsAsync(
        IAccountRegistry registry, BulkEmailItem[] items)
    {
        var result = new Dictionary<string, (AccountInfo?, string?)>();
        foreach (var accountId in items.Select(item => item.AccountId).Distinct())
        {
            try
            {
                var account = await registry.GetAccountAsync(accountId);
                result[accountId] = account switch
                {
                    null => (null, $"Account '{accountId}' not found"),
                    _ when DescribeInactiveAccount(account) is { } inactive => (null, inactive),
                    _ when !AccountCapabilities.IsAllowed(account, AccountPermission.EmailRead) =>
                        (null, $"Account '{accountId}' does not permit {AccountPermissions.Describe(AccountPermission.EmailRead)}"),
                    _ => (account, null)
                };
            }
            catch (McpAccountAccessException ex)
            {
                // One denied account must not fail the other items in the batch.
                result[accountId] = (null, ex.Message);
            }
        }

        return result;
    }

    /// <summary>
    /// Resolves an explicitly requested account and verifies it permits
    /// <paramref name="permission"/>. Used when the caller named an account, so a denial is
    /// an error rather than something to silently skip.
    /// </summary>
    public static async Task<AccountInfo> RequireAccountAsync(
        IAccountRegistry registry,
        string accountId,
        AccountPermission permission)
    {
        var account = await RequireAccountAsync(registry, accountId);
        RequirePermission(account, permission);
        return account;
    }

    /// <summary>
    /// Throws when the account does not permit <paramref name="permission"/>, listing what it
    /// does permit so the caller can pick a different account instead of retrying blindly.
    /// </summary>
    public static void RequirePermission(AccountInfo account, AccountPermission permission)
    {
        if (AccountCapabilities.IsAllowed(account, permission))
            return;

        var granted = AccountPermissions.AllPermissions
            .Where(p => AccountCapabilities.IsAllowed(account, p))
            .Select(AccountPermissions.ToPropertyName)
            .ToList();

        var permitted = granted.Count > 0
            ? $"Permitted on this account: {string.Join(", ", granted)}."
            : "This account permits no operations.";

        throw new McpException(
            $"Account '{account.Id}' does not permit {AccountPermissions.Describe(permission)}. {permitted}");
    }

    /// <summary>
    /// Narrows a fan-out set to the accounts permitting <paramref name="permission"/>, logging
    /// each skip. Unlike <see cref="RequirePermission"/> this is silent to the caller: the user
    /// asked for "all accounts", so accounts that opt out are simply not part of "all".
    /// </summary>
    public static List<AccountInfo> FilterByPermission(
        IEnumerable<AccountInfo> accounts,
        AccountPermission permission,
        ILogger logger,
        string toolName)
    {
        var allowed = new List<AccountInfo>();

        foreach (var account in accounts)
        {
            if (AccountCapabilities.IsAllowed(account, permission))
            {
                allowed.Add(account);
                continue;
            }

            logger.LogInformation(
                "Skipping account {AccountId} in {Tool}: does not permit {Permission}",
                account.Id, toolName, AccountPermissions.ToPropertyName(permission));
        }

        return allowed;
    }

    /// <summary>
    /// The account a tool uses when the caller named none: the one with the highest
    /// <see cref="AccountInfo.Priority"/>, and the first configured one among equals.
    /// </summary>
    public static AccountInfo? PickDefaultAccount(IEnumerable<AccountInfo> candidates) =>
        candidates.OrderByDescending(a => a.Priority).FirstOrDefault();

    /// <summary>
    /// The account a tool writes to: the named one, or else the default among the enabled accounts
    /// that permit <paramref name="permission"/>. An account that doesn't permit it is never the
    /// default, whatever its priority.
    /// </summary>
    public static async Task<AccountInfo> ResolveAccountAsync(
        IAccountRegistry registry, string? accountId, AccountPermission permission, ILogger logger, string toolName)
    {
        if (!string.IsNullOrEmpty(accountId))
            return await RequireAccountAsync(registry, accountId, permission);

        return PickDefaultAccount(FilterByPermission(registry.GetEnabledAccounts(), permission, logger, toolName))
            ?? throw new McpException($"No enabled account permits {toolName.Replace('_', ' ')}");
    }

    /// <summary>
    /// Throws when an explicitly named account has no pinned emails (see
    /// <see cref="AccountCapabilities.HasEmailPins"/>).
    /// </summary>
    public static void RequireEmailPins(AccountInfo account)
    {
        if (!AccountCapabilities.HasEmailPins(account))
            throw new McpException(
                $"Account '{account.Id}' does not support pinned emails. {Providers.EmailPins.UnsupportedMessage}");
    }

    /// <summary>
    /// Narrows a pinned-only fan-out to the accounts that have pins. The others can't hold a
    /// pinned email, so skipping them loses nothing.
    /// </summary>
    public static List<AccountInfo> FilterByEmailPins(IEnumerable<AccountInfo> accounts)
    {
        var withPins = accounts.Where(AccountCapabilities.HasEmailPins).ToList();
        return withPins.Count > 0
            ? withPins
            : throw new McpException($"No account supports pinned emails. {Providers.EmailPins.UnsupportedMessage}");
    }

    /// <summary>
    /// What a fan-out read tool tells the caller when the server has no enabled accounts at all.
    /// Says how to fix it, since the agent can only relay it to the user. Names both routes: the
    /// stdio server registers the same tools and has no admin console.
    /// </summary>
    public const string NoAccountsConfiguredMessage =
        "No enabled accounts are configured on this server. Add one in the admin console " +
        "(HTTP server) or with the CLI (e.g. 'adjutant-cli add-m365-account'), or enable an existing one.";

    /// <summary>
    /// The <c>warnings</c> entry a fan-out read tool returns, alongside an empty result, when the
    /// server has no accounts to fan out to. "No accounts" is the limiting case of skipping
    /// unusable accounts, so it is not an error. It has no <c>accountId</c>: it is not about one account.
    /// </summary>
    public static object NoAccountsConfiguredWarning() => new { warning = NoAccountsConfiguredMessage };

    /// <summary>
    /// Throws a permission-aware "nothing to query" error for a fan-out that filtered down to
    /// nothing, so the caller learns the accounts exist but are scoped out rather than seeing
    /// a bare "no accounts found".
    /// </summary>
    public static McpException NoPermittedAccounts(AccountPermission permission) =>
        new(DescribeNoPermittedAccounts(permission));

    /// <summary>
    /// The <see cref="NoPermittedAccounts"/> text as a <c>warnings</c> entry, for the calendar
    /// fan-outs: they report an unreadable account as a warning rather than an error (an
    /// email-only server asking for events is not a failure), but the caller must still be able
    /// to tell "scoped out" from "no events".
    /// </summary>
    public static object NoPermittedAccountsWarning(AccountPermission permission) =>
        new { warning = DescribeNoPermittedAccounts(permission) };

    private static string DescribeNoPermittedAccounts(AccountPermission permission) =>
        $"No accounts permit {AccountPermissions.Describe(permission)}. " +
        "Use list_accounts to see each account's permissions.";

    /// <summary>
    /// The accounts an all-accounts fan-out starts from: the enabled ones. When there are none,
    /// adds <see cref="NoAccountsConfiguredWarning"/> to <paramref name="warnings"/>, so every
    /// fan-out reports an empty or all-disabled server the same way.
    /// </summary>
    public static List<AccountInfo> GetFanOutAccounts(IAccountRegistry registry, List<object> warnings)
    {
        var accounts = registry.GetEnabledAccounts().ToList();
        if (accounts.Count == 0)
            warnings.Add(NoAccountsConfiguredWarning());
        return accounts;
    }

    /// <summary>
    /// Builds the exception a tool throws when a provider call fails: <c>"Failed to {action}."</c>,
    /// followed by a sanitized summary of the provider error when there is one (Graph code and
    /// message, Google reason, IMAP/SMTP response, <see cref="ProviderOperationException"/>
    /// message) and a retry hint for transient failures. Unrecognized exceptions add nothing, so
    /// their messages stay server-side.
    /// </summary>
    public static McpException Failure(string action, Exception ex) =>
        new(DescribeItemFailure(action, ex), ex);

    /// <summary>
    /// The <see cref="Failure"/> message as a string, for a bulk tool's per-item <c>error</c>.
    /// </summary>
    public static string DescribeItemFailure(string action, Exception ex)
    {
        var detail = ProviderErrorFormatter.Format(ex);
        return detail is null ? $"Failed to {action}." : $"Failed to {action}: {detail}";
    }

    /// <summary>
    /// Builds a short, client-safe description of why reading <paramref name="what"/> from one
    /// account failed, for a fan-out tool's per-account <c>warnings</c> entry. Distinguishes
    /// "re-authenticate" (actionable by the user) from provider API and network errors so a
    /// failure is never indistinguishable from an account that simply has no data.
    /// </summary>
    public static string DescribeAccountFailure(Exception ex, string what)
    {
        switch (ex)
        {
            case AccountAuthenticationRequiredException:
                return ex.Message;

            case NotSupportedException:
                return $"This account does not support retrieving {what}.";

            default:
                var detail = ProviderErrorFormatter.Format(ex);
                return detail is null
                    ? $"Failed to retrieve {what} from this account."
                    : $"Failed to retrieve {what} from this account: {detail}";
        }
    }
}
