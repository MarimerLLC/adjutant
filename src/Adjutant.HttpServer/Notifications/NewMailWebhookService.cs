using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using Microsoft.Extensions.Options;

namespace Adjutant.HttpServer.Notifications;

/// <summary>
/// Calls the configured webhook when new mail arrives in the inbox of a watched account
/// (<see cref="NewMailWebhookConfiguration"/>). IMAP servers with IDLE announce new mail; every
/// other account is polled. The request holds the account ID and email IDs, never mail content.
///
/// The mail that the webhook already knows about is saved only after the webhook accepted it, so a
/// failed call is repeated, together with mail that arrived since, also after a restart.
/// </summary>
/// <param name="statePath">Overridable for tests; defaults to the shared data directory.</param>
public sealed class NewMailWebhookService(
    IOptionsMonitor<AdjutantConfiguration> configuration,
    IAccountRegistry registry,
    IAccountOwnerStatus owners,
    IProviderServiceFactory providers,
    IHttpClientFactory httpClients,
    ILogger<NewMailWebhookService> logger,
    string? statePath = null) : BackgroundService
{
    public const string HttpClientName = "NewMailWebhook";

    /// <summary>The newest emails that are remembered, and the most that one request can report.</summary>
    internal const int WindowSize = 50;

    /// <summary>The newest emails that a check reads to see if there is anything new.</summary>
    private const int PeekSize = 5;

    private const double MaxRetrySeconds = 600;

    private readonly string _statePath = statePath ?? Path.Combine(ConfigurationPaths.GetDataDirectory(), "new-mail-webhook.json");
    private Dictionary<string, SeenMail>? _seen;
    private readonly Lock _gate = new();

    /// <summary>How long to wait after the first new email, so that a burst becomes one request.</summary>
    internal TimeSpan BatchDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The newest emails at the last check. Another email is new unless it is older than
    /// <paramref name="Since"/>: then it only moved up because newer emails left the inbox.
    /// </summary>
    internal sealed record SeenMail(HashSet<string> Ids, DateTime Since)
    {
        public bool IsNew(EmailMessage email) => !Ids.Contains(email.Id) && email.ReceivedDateTime >= Since;

        /// <summary>The last hour always counts, because a provider can list emails out of order.</summary>
        public static SeenMail From(IReadOnlyList<EmailMessage> emails) => new(
            emails.Select(e => e.Id).ToHashSet(),
            emails.Select(e => e.ReceivedDateTime).Append(DateTime.UtcNow.AddHours(-1)).Min());
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            // The registry subscribed first (it is a dependency), so it has reloaded when this runs.
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = configuration.OnChange(_ => changed.TrySetResult());
            using var watching = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);

            var settings = configuration.CurrentValue.NewMailWebhook;
            var watchers = AccountsToWatch(settings).Select(id => WatchAsync(id, settings, watching.Token)).ToList();

            await Task.WhenAny(changed.Task, Task.Delay(Timeout.Infinite, stoppingToken));
            await watching.CancelAsync();
            await Task.WhenAll(watchers);
        }
    }

    private IEnumerable<string> AccountsToWatch(NewMailWebhookConfiguration settings)
    {
        if (string.IsNullOrWhiteSpace(settings.Url))
            return [];

        if (!Uri.TryCreate(settings.Url, UriKind.Absolute, out var url) || (url.Scheme != "https" && url.Scheme != "http"))
        {
            logger.LogError("The new mail webhook is off: Adjutant:NewMailWebhook:Url is not an http or https address");
            return [];
        }

        var accounts = settings.Accounts.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (accounts.Count == 0)
            logger.LogWarning("The new mail webhook watches nothing: Adjutant:NewMailWebhook:Accounts is empty");
        else
            logger.LogInformation("The new mail webhook watches {Count} account(s)", accounts.Count);
        return accounts;
    }

    private async Task WatchAsync(string accountId, NewMailWebhookConfiguration settings, CancellationToken ct)
    {
        double interval = Math.Clamp(settings.PollIntervalSeconds, 1, 86400);
        var failures = 0;

        async Task CheckAndResetAsync()
        {
            await CheckAsync(accountId, settings, ct);
            failures = 0;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (await GetProviderAsync(accountId) is IImapProviderService imap)
                    await imap.WatchInboxAsync(accountId, CheckAndResetAsync, ct);

                while (true)
                {
                    await CheckAndResetAsync();
                    await Task.Delay(TimeSpan.FromSeconds(interval), ct);
                }
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                var retry = Math.Min(interval * Math.Pow(2, failures++), Math.Max(interval, MaxRetrySeconds));
                logger.LogWarning(ex, "New mail check for account {AccountId} failed; next try in {Seconds} s", accountId, retry);
                await Task.Delay(TimeSpan.FromSeconds(retry), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    /// <summary>Reports the emails that arrived since the last check. The first check of an account only remembers its emails.</summary>
    internal async Task CheckAsync(string accountId, NewMailWebhookConfiguration settings, CancellationToken ct)
    {
        var provider = await GetProviderAsync(accountId);
        if (GetSeen(accountId) is not { } seen)
        {
            SetSeen(accountId, SeenMail.From(await ListAsync(WindowSize)));
            return;
        }

        if (!(await ListAsync(PeekSize)).Any(seen.IsNew))
            return;

        await Task.Delay(BatchDelay, ct);
        var emails = await ListAsync(WindowSize);
        var newIds = emails.Where(seen.IsNew).Select(e => e.Id).ToList();
        if (newIds.Count > 0)
        {
            await SendAsync(accountId, newIds, settings, ct);
            logger.LogInformation("Reported {Count} new email(s) of account {AccountId} to the webhook", newIds.Count, accountId);
        }
        SetSeen(accountId, SeenMail.From(emails));

        async Task<List<EmailMessage>> ListAsync(int count) =>
            (await provider.GetEmailsAsync(accountId, count, folder: "inbox", cancellationToken: ct)).ToList();
    }

    /// <summary>The account's provider, or an exception when an MCP client couldn't read its mail either.</summary>
    private async Task<IProviderService> GetProviderAsync(string accountId)
    {
        var account = await registry.GetAccountAsync(accountId)
            ?? throw new InvalidOperationException("The account doesn't exist.");
        var ownerDisabled = account.Owner is { } owner && !owners.IsOwnerEnabled(owner, account.OrganizationId);
        var state = AccountActivity.Check(account, ownerDisabled);
        if (state != AccountInactiveReason.Active)
            throw new InvalidOperationException($"The account is not active ({AccountActivity.Describe(state)}).");
        if (!AccountCapabilities.IsAllowed(account, AccountPermission.EmailRead))
            throw new InvalidOperationException("The account doesn't allow reading email.");
        return providers.GetProvider(account.Provider);
    }

    private async Task SendAsync(string accountId, List<string> emailIds, NewMailWebhookConfiguration settings, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new
        {
            type = "new_mail",
            // The same for a repeated request, so the receiver can drop a duplicate.
            eventId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', [accountId, .. emailIds.Order(StringComparer.Ordinal)])))),
            accountId,
            emailIds
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, settings.Url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        foreach (var (name, value) in settings.Headers)
        {
            // Trimmed: a secret read from a file often ends with a line break, which breaks the request.
            if (!request.Headers.TryAddWithoutValidation(name, value.Trim()))
                throw new InvalidOperationException($"The webhook header '{name}' can't be set.");
        }

        using var response = await httpClients.CreateClient(HttpClientName)
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
    }

    private SeenMail? GetSeen(string accountId)
    {
        lock (_gate)
        {
            return (_seen ??= LoadSeen()).GetValueOrDefault(accountId);
        }
    }

    private void SetSeen(string accountId, SeenMail seen)
    {
        lock (_gate)
        {
            // Memory first: if the file can't be written, the running server still doesn't report twice.
            (_seen ??= LoadSeen())[accountId] = seen;
            var temp = _statePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_seen));
            File.Move(temp, _statePath, overwrite: true);
        }
    }

    private Dictionary<string, SeenMail> LoadSeen()
    {
        var seen = new Dictionary<string, SeenMail>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(_statePath))
            {
                foreach (var (id, mail) in JsonSerializer.Deserialize<Dictionary<string, SeenMail>>(File.ReadAllText(_statePath)) ?? [])
                    seen[id] = mail;
            }
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "The new mail webhook state is not readable; mail that arrived while the server was stopped is not reported");
        }
        return seen;
    }
}
