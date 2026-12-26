using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Security;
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
    private readonly PasswordProtector? _passwordProtector;

    /// <param name="passwordProtector">
    /// Decrypts the client secret of provider records. Without it, a record's secret goes to the
    /// provider services as stored.
    /// </param>
    public AccountRegistry(
        IOptionsMonitor<AdjutantConfiguration> configuration,
        ILogger<AccountRegistry> logger,
        PasswordProtector? passwordProtector = null)
    {
        _logger = logger;
        _passwordProtector = passwordProtector;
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

            var providers = BuildProvidersDictionary(config.Providers);
            foreach (var stored in config.Accounts)
            {
                var account = ResolveProvider(stored, providers);
                accounts[account.Id] = account;

                var domains = account.Domains.Count > 0
                    ? string.Join(", ", account.Domains)
                    : "(none)";
                var status = AccountActivity.Describe(AccountActivity.Check(account));

                _logger.LogInformation(
                    "  Account: {AccountId} | Provider: {Provider} | Domains: {Domains} | Status: {Status} | Priority: {Priority}",
                    account.Id,
                    account.Provider,
                    domains,
                    status,
                    account.Priority);
            }

            var enabledCount = accounts.Values.Count(AccountActivity.IsActive);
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

    private Dictionary<string, ProviderDefinition> BuildProvidersDictionary(List<ProviderDefinition>? providers)
    {
        var result = new Dictionary<string, ProviderDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers ?? [])
        {
            if (string.IsNullOrWhiteSpace(provider.Id))
                continue;
            if (!result.TryAdd(provider.Id, provider))
                _logger.LogWarning("Provider record {ProviderId} is defined more than once; the first definition is used", provider.Id);
            else if (EffectiveProviderConfig.IgnoredRecordKeys(provider) is { Count: > 0 } ignored)
                _logger.LogWarning("Provider record {ProviderId} sets keys that a {Type} record cannot set; they are ignored: {Keys}",
                    provider.Id, provider.Type, string.Join(", ", ignored));
        }
        return result;
    }

    /// <summary>
    /// Merges the account with its provider record (see <see cref="EffectiveProviderConfig"/>).
    /// An account whose record is missing, disabled or does not fit is loaded as disabled and
    /// without provider settings, so no tool can use it.
    /// </summary>
    private AccountInfo ResolveProvider(AccountInfo account, Dictionary<string, ProviderDefinition> providers)
    {
        if (string.IsNullOrWhiteSpace(account.ProviderId))
            return account;

        providers.TryGetValue(account.ProviderId, out var provider);
        Func<string, string>? unprotect = _passwordProtector is null ? null : _passwordProtector.Unprotect;
        var effective = EffectiveProviderConfig.Resolve(account, provider, unprotect);
        if (!effective.IsUsable)
        {
            _logger.LogWarning(
                "Account {AccountId} is inactive: its provider record {ProviderId} is not usable ({Reason})",
                account.Id, account.ProviderId, effective.Status);
        }
        return effective.Account;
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

    /// <summary>The active accounts (see <see cref="AccountActivity"/>).</summary>
    public IEnumerable<AccountInfo> GetEnabledAccounts()
    {
        return _accounts.Values.Where(AccountActivity.IsActive);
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
