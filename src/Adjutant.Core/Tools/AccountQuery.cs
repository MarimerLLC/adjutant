using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Microsoft.Extensions.Logging;

namespace Adjutant.Core.Tools;

/// <summary>What the tools that read one account or all accounts have in common.</summary>
internal static class AccountQuery
{
    /// <summary>
    /// The named account, or all enabled accounts that permit <paramref name="permission"/>.
    /// A named account that doesn't permit it is an error. In a query for all accounts it is
    /// skipped, because it simply isn't part of "all"; this also covers providers that lack the
    /// feature. When that skips every account, the call fails, or gets a warning with
    /// <paramref name="warnWhenNonePermitted"/>.
    /// </summary>
    public static async Task<List<AccountInfo>> SelectAccountsAsync(
        IAccountRegistry registry, string? accountId, AccountPermission permission, List<object> warnings,
        ILogger logger, string toolName, bool warnWhenNonePermitted = false)
    {
        if (!string.IsNullOrEmpty(accountId))
            return [await ToolGuard.RequireAccountAsync(registry, accountId, permission)];

        var enabled = ToolGuard.GetFanOutAccounts(registry, warnings);
        if (enabled.Count == 0)
            return enabled;

        var permitted = ToolGuard.FilterByPermission(enabled, permission, logger, toolName);
        if (permitted.Count == 0)
        {
            if (!warnWhenNonePermitted)
                throw ToolGuard.NoPermittedAccounts(permission);
            warnings.Add(ToolGuard.NoPermittedAccountsWarning(permission));
        }
        return permitted;
    }

    /// <summary>
    /// As <see cref="SelectAccountsAsync"/> for reading emails. With <paramref name="pinnedOnly"/>,
    /// only accounts that have pinned emails qualify.
    /// </summary>
    public static async Task<List<AccountInfo>> SelectEmailAccountsAsync(
        IAccountRegistry registry, string? accountId, bool pinnedOnly, List<object> warnings,
        ILogger logger, string toolName)
    {
        var accounts = await SelectAccountsAsync(
            registry, accountId, AccountPermission.EmailRead, warnings, logger, toolName);
        if (!pinnedOnly || accounts.Count == 0)
            return accounts;

        if (string.IsNullOrEmpty(accountId))
            return ToolGuard.FilterByEmailPins(accounts);
        ToolGuard.RequireEmailPins(accounts[0]);
        return accounts;
    }

    /// <summary>
    /// Runs <paramref name="query"/> on all accounts in parallel and joins the results. An account
    /// that fails is added to <paramref name="warnings"/>, so that it can be told apart from one
    /// with no data.
    /// </summary>
    /// <param name="what">What is read, for the warning, for example <c>emails</c>.</param>
    public static async Task<List<T>> RunAsync<T>(
        IEnumerable<AccountInfo> accounts, IProviderServiceFactory providerFactory, List<object> warnings,
        ILogger logger, string toolName, string what, Func<IProviderService, AccountInfo, Task<IEnumerable<T>>> query)
    {
        var results = await Task.WhenAll(accounts.Select(async account =>
        {
            try
            {
                return await query(providerFactory.GetProvider(account.Provider), account);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in {Tool} for account {AccountId}", toolName, account.Id);
                lock (warnings)
                {
                    warnings.Add(new { accountId = account.Id, error = ToolGuard.DescribeAccountFailure(ex, what) });
                }
                return [];
            }
        }));
        return results.SelectMany(r => r).ToList();
    }
}
