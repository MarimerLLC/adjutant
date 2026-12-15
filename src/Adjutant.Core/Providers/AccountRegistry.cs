using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Adjutant.Core.Providers;

/// <summary>
/// In-memory account registry loaded from configuration.
/// Subscribes to IOptionsMonitor to hot-reload when the config file changes.
/// </summary>
public class AccountRegistry : IAccountRegistry, IAccountChangeNotifier, IDisposable
{
    private volatile Dictionary<string, AccountInfo> _accounts;
    private readonly ILogger<AccountRegistry> _logger;
    private readonly IDisposable? _changeSubscription;

    public AccountRegistry(IOptionsMonitor<AdjutantConfiguration> configuration, ILogger<AccountRegistry> logger)
    {
        _logger = logger;
        _accounts = BuildAccountsDictionary(configuration.CurrentValue);

        _changeSubscription = configuration.OnChange(config =>
        {
            _logger.LogInformation("Configuration change detected, reloading accounts...");
            var previous = _accounts;
            _accounts = BuildAccountsDictionary(config);
            NotifyChangedAccounts(previous, _accounts);
        });
    }

    /// <inheritdoc/>
    public event Action<string>? AccountChanged;

    /// <summary>
    /// Tells providers about each account that the reload removed or changed, so that they drop
    /// the connections and data cached for it. Another account can then reuse the ID safely.
    /// </summary>
    private void NotifyChangedAccounts(Dictionary<string, AccountInfo> previous, Dictionary<string, AccountInfo> current)
    {
        var handlers = AccountChanged;
        if (handlers is null)
            return;

        foreach (var (accountId, account) in previous)
        {
            if (current.TryGetValue(accountId, out var updated) && account.HasSameConnection(updated))
                continue;

            _logger.LogInformation("Account {AccountId} was removed or reconfigured; dropping its cached provider state", accountId);
            foreach (var handler in handlers.GetInvocationList().Cast<Action<string>>())
            {
                try
                {
                    handler(accountId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to drop cached provider state for account {AccountId}", accountId);
                }
            }
        }
    }

    private Dictionary<string, AccountInfo> BuildAccountsDictionary(AdjutantConfiguration config)
    {
        var accounts = new Dictionary<string, AccountInfo>(StringComparer.OrdinalIgnoreCase);

        if (config.Accounts is { Count: > 0 })
        {
            _logger.LogInformation("Loading {Count} account(s) from configuration...", config.Accounts.Count);

            foreach (var account in config.Accounts)
            {
                accounts[account.Id] = account;

                var domains = account.Domains.Count > 0
                    ? string.Join(", ", account.Domains)
                    : "(none)";
                var status = account.Enabled ? "enabled" : "disabled";

                _logger.LogInformation(
                    "  Account: {AccountId} | Provider: {Provider} | Domains: {Domains} | Status: {Status} | Priority: {Priority}",
                    account.Id,
                    account.Provider,
                    domains,
                    status,
                    account.Priority);
            }

            var enabledCount = accounts.Values.Count(a => a.Enabled);
            _logger.LogInformation("Account registry initialized: {EnabledCount} enabled, {DisabledCount} disabled",
                enabledCount, accounts.Count - enabledCount);
        }
        else
        {
            _logger.LogWarning("No accounts found in configuration. Add accounts in the admin console " +
                "(/admin/ui on the HTTP server) or with the CLI (adjutant-cli add-m365-account, add-google-account, ...).");
        }

        return accounts;
    }

    public Task<IEnumerable<AccountInfo>> GetAllAccountsAsync()
    {
        return Task.FromResult<IEnumerable<AccountInfo>>(_accounts.Values);
    }

    public Task<AccountInfo?> GetAccountAsync(string accountId)
    {
        var account = _accounts.TryGetValue(accountId, out var acc) ? acc : null;
        return Task.FromResult(account);
    }

    public IEnumerable<AccountInfo> GetEnabledAccounts()
    {
        return _accounts.Values.Where(a => a.Enabled);
    }

    public IEnumerable<AccountInfo> GetAccountsByProvider(string provider)
    {
        return _accounts.Values.Where(a =>
            string.Equals(a.Provider, provider, StringComparison.OrdinalIgnoreCase));
    }

    public IEnumerable<AccountInfo> GetAccountsByDomain(string domain)
    {
        return _accounts.Values.Where(a =>
            a.Domains.Any(d => string.Equals(d, domain, StringComparison.OrdinalIgnoreCase)));
    }

    public void Dispose()
    {
        _changeSubscription?.Dispose();
    }
}
