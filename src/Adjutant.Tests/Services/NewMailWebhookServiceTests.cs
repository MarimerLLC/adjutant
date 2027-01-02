using System.Net;
using System.Text.Json;
using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using Adjutant.HttpServer.Notifications;
using Adjutant.Tests.Helpers;
using Microsoft.Extensions.Logging;
using Rocks;

namespace Adjutant.Tests.Services;

[TestClass]
public class NewMailWebhookServiceTests
{
    private const string Url = "https://hooks.example.com/url-secret";

    private readonly string _statePath = Path.Combine(Path.GetTempPath(), $"new-mail-{Guid.NewGuid():N}.json");
    private readonly List<EmailMessage> _inbox = [Mail("old", minutesAgo: 600)];
    private readonly Webhook _webhook = new();
    private readonly LogCollector _log = new();
    private AccountInfo _account = TestData.CreateAccount(id: "work", owner: "alice@example.com");
    private bool _ownerEnabled = true;
    private int _reads;

    [TestCleanup]
    public void Cleanup() => File.Delete(_statePath);

    [TestMethod]
    public async Task TheFirstCheckOnlyRemembersTheInbox()
    {
        var service = CreateService();

        await CheckAsync(service);
        await CheckAsync(service);

        Assert.AreEqual(0, _webhook.Requests.Count);
    }

    [TestMethod]
    public async Task NewEmailsGoOutInOneRequestWithTheHeadersAndWithoutContent()
    {
        var service = CreateService();
        await CheckAsync(service);

        _inbox.AddRange([Mail("a", 2), Mail("b", 1)]);
        await CheckAsync(service);
        await CheckAsync(service);

        var (authorization, body) = _webhook.Requests.Single();
        Assert.AreEqual("Bearer header-secret", authorization);
        using var json = JsonDocument.Parse(body);
        CollectionAssert.AreEquivalent(new[] { "type", "eventId", "accountId", "emailIds" },
            json.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.AreEqual("new_mail", json.RootElement.GetProperty("type").GetString());
        Assert.AreEqual("work", json.RootElement.GetProperty("accountId").GetString());
        CollectionAssert.AreEqual(new[] { "b", "a" }, EmailIds(body));
    }

    [TestMethod]
    public async Task ARefusedRequestIsRepeatedWithTheSameEventId()
    {
        var service = CreateService();
        await CheckAsync(service);
        _inbox.Add(Mail("a", 2));

        _webhook.Status = HttpStatusCode.ServiceUnavailable;
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => CheckAsync(service));
        _webhook.Status = HttpStatusCode.Accepted;
        await CheckAsync(service);
        await CheckAsync(service);

        Assert.AreEqual(2, _webhook.Requests.Count);
        Assert.AreEqual(_webhook.Requests[0].Body, _webhook.Requests[1].Body);
    }

    [TestMethod]
    public async Task ARedirectIsAFailure()
    {
        var service = CreateService();
        await CheckAsync(service);
        _inbox.Add(Mail("a", 2));

        _webhook.Status = HttpStatusCode.Redirect;

        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => CheckAsync(service));
    }

    [TestMethod]
    public async Task MailThatArrivedWhileTheServerWasStoppedIsReportedAfterTheRestart()
    {
        await CheckAsync(CreateService());
        _inbox.Add(Mail("a", 2));

        await CheckAsync(CreateService());

        CollectionAssert.AreEqual(new[] { "a" }, EmailIds(_webhook.Requests.Single().Body));
    }

    [TestMethod]
    public async Task AnUnreadableStateFileStartsOver()
    {
        File.WriteAllText(_statePath, "{ broken");

        await CheckAsync(CreateService());

        Assert.AreEqual(0, _webhook.Requests.Count);
        Assert.IsTrue(_log.Lines.Any(l => l.Contains("state is not readable")));
    }

    [TestMethod]
    public async Task OlderMailThatMovesUpAfterADeletionIsNotReported()
    {
        _inbox.Clear();
        _inbox.AddRange(Enumerable.Range(0, NewMailWebhookService.WindowSize + 20).Select(i => Mail($"m{i}", 100 + i)));
        var service = CreateService();
        await CheckAsync(service);

        _inbox.RemoveRange(0, NewMailWebhookService.WindowSize);
        await CheckAsync(service);
        _inbox.Add(Mail("new", 1));
        await CheckAsync(service);

        CollectionAssert.AreEqual(new[] { "new" }, EmailIds(_webhook.Requests.Single().Body));
    }

    [TestMethod]
    public async Task MailThatTheProviderListsOutOfOrderIsStillReported()
    {
        _inbox.Add(Mail("newest", 1));
        var service = CreateService();
        await CheckAsync(service);

        _inbox.Add(Mail("late", 3));
        await CheckAsync(service);

        CollectionAssert.AreEqual(new[] { "late" }, EmailIds(_webhook.Requests.Single().Body));
    }

    [TestMethod]
    [DataRow("disabled")]
    [DataRow("owner disabled")]
    [DataRow("no email read")]
    [DataRow("no email")]
    public async Task AnAccountThatToolsCannotReadIsNotRead(string reason)
    {
        _ownerEnabled = reason != "owner disabled";
        _account = TestData.CreateAccount(id: "work", owner: "alice@example.com",
            provider: reason == "no email" ? "ics" : "microsoft365",
            enabled: reason != "disabled",
            permissions: reason == "no email read" ? new AccountPermissions { EmailRead = false } : null);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => CheckAsync(CreateService()));

        Assert.AreEqual(0, _reads);
    }

    [TestMethod]
    public async Task ARunningServicePollsFollowsConfigurationChangesAndLogsNoSecrets()
    {
        var configuration = new TestOptionsMonitor<AdjutantConfiguration>(new AdjutantConfiguration());
        using var service = CreateService(configuration);
        await service.StartAsync(CancellationToken.None);
        await Task.Delay(200);
        Assert.AreEqual(0, _reads, "Off by default.");

        configuration.Set(new AdjutantConfiguration { NewMailWebhook = Settings() });
        await WaitUntilAsync(() => _reads > 0);
        _webhook.Status = HttpStatusCode.Unauthorized;
        lock (_inbox) _inbox.Add(Mail("a", 1));
        await WaitUntilAsync(() => _webhook.Requests.Count > 0);
        _webhook.Status = HttpStatusCode.Accepted;
        await WaitUntilAsync(() => _log.Lines.Any(l => l.Contains("Reported 1 new email")));

        configuration.Set(new AdjutantConfiguration());
        await Task.Delay(200);
        var reads = _reads;
        await Task.Delay(1500);
        Assert.AreEqual(reads, _reads, "Turned off again.");
        await service.StopAsync(CancellationToken.None);

        Assert.IsTrue(_log.Lines.Any(l => l.Contains("401")), "The failure is logged.");
        Assert.IsFalse(_log.Lines.Any(l => l.Contains("secret")), string.Join('\n', _log.Lines));
    }

    [TestMethod]
    [DataRow("file:///etc/passwd")]
    [DataRow("hooks.example.com")]
    public async Task AnAddressThatIsNotHttpTurnsTheWebhookOff(string url)
    {
        var settings = Settings();
        settings.Url = url;
        using var service = CreateService(new(new AdjutantConfiguration { NewMailWebhook = settings }));

        await service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => _log.Lines.Any(l => l.Contains("not an http or https address")));
        await service.StopAsync(CancellationToken.None);

        Assert.AreEqual(0, _reads);
    }

    private static NewMailWebhookConfiguration Settings() => new()
    {
        Url = Url,
        Headers = new() { ["Authorization"] = "Bearer header-secret\n" },
        Accounts = ["work"],
        PollIntervalSeconds = 1
    };

    private static Task CheckAsync(NewMailWebhookService service) =>
        service.CheckAsync("work", Settings(), CancellationToken.None);

    private NewMailWebhookService CreateService(TestOptionsMonitor<AdjutantConfiguration>? configuration = null)
    {
        var registry = new IAccountRegistryCreateExpectations();
        registry.Setups.GetAccountAsync("work").Callback(_ => Task.FromResult<AccountInfo?>(_account)).ExpectedCallCount(int.MaxValue);
        var provider = new IProviderServiceCreateExpectations();
        provider.Setups.GetEmailsAsync("work", Arg.Any<int>(), false, "inbox", false, false, Arg.Any<CancellationToken>())
            .Callback((_, count, _, _, _, _, _) =>
            {
                Interlocked.Increment(ref _reads);
                lock (_inbox)
                    return Task.FromResult<IEnumerable<EmailMessage>>(_inbox.OrderByDescending(e => e.ReceivedDateTime).Take(count).ToList());
            }).ExpectedCallCount(int.MaxValue);
        var factory = new IProviderServiceFactoryCreateExpectations();
        factory.Setups.GetProvider(Arg.Any<string>()).ReturnValue(provider.Instance()).ExpectedCallCount(int.MaxValue);

        return new NewMailWebhookService(configuration ?? new(new AdjutantConfiguration()), registry.Instance(),
            new Owners(() => _ownerEnabled), factory.Instance(), _webhook, _log, _statePath)
        {
            BatchDelay = TimeSpan.Zero
        };
    }

    private static EmailMessage Mail(string id, int minutesAgo) => new()
    {
        Id = id,
        AccountId = "work",
        Subject = "Private subject",
        ReceivedDateTime = DateTime.UtcNow.AddMinutes(-minutesAgo)
    };

    private static string[] EmailIds(string body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("emailIds").EnumerateArray().Select(e => e.GetString()!).ToArray();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!condition())
            await Task.Delay(20, timeout.Token);
    }

    private sealed class Owners(Func<bool> enabled) : IAccountOwnerStatus
    {
        public bool IsOwnerEnabled(string owner, string organizationId) => enabled();
    }

    private sealed class Webhook : HttpMessageHandler, IHttpClientFactory
    {
        private readonly List<(string? Authorization, string Body)> _requests = [];

        public HttpStatusCode Status { get; set; } = HttpStatusCode.Accepted;

        public IReadOnlyList<(string? Authorization, string Body)> Requests
        {
            get { lock (_requests) return _requests.ToList(); }
        }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual(Url, request.RequestUri!.ToString());
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            lock (_requests) _requests.Add((request.Headers.Authorization?.ToString(), body));
            return new HttpResponseMessage(Status);
        }
    }

    private sealed class LogCollector : ILogger<NewMailWebhookService>
    {
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines
        {
            get { lock (_lines) return _lines.ToList(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add($"{formatter(state, exception)} {exception}");
        }
    }
}
