using System.Net;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Services;
using Adjutant.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using Rocks;

namespace Adjutant.Tests.Providers;

/// <summary>
/// An ICS feed is fetched with redirects followed by the service, not the handler, so every
/// hop must pass the account's provider record. Otherwise an allowed feed host could redirect
/// a member's request to a host the record does not allow.
/// </summary>
[TestClass]
public class IcsRedirectPolicyTests
{
    private const string Feed = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//test//EN\r\nEND:VCALENDAR\r\n";

    /// <summary>Answers from a map of URL to response; records every URL it was asked for.</summary>
    private sealed class MapHandler(Dictionary<string, Func<HttpResponseMessage>> routes) : HttpMessageHandler
    {
        public List<string> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Requested.Add(url);
            return Task.FromResult(routes.TryGetValue(url, out var respond)
                ? respond()
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static HttpResponseMessage Redirect(string location) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(location) } };

    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK) { Content = new StringContent(Feed) };

    /// <summary>An ICS account linked to a record that allows only feeds.example.com.</summary>
    private static AccountInfo LinkedAccount(string icsUrl)
    {
        var stored = TestData.CreateAccount(id: "acc-ics", provider: "ics",
            providerConfig: new() { ["icsUrl"] = icsUrl });
        stored = new AccountInfo
        {
            Id = stored.Id,
            DisplayName = stored.DisplayName,
            Provider = "ics",
            ProviderId = "feeds",
            ProviderConfig = stored.ProviderConfig
        };
        var record = new ProviderDefinition
        {
            Id = "feeds",
            DisplayName = "Feeds",
            Type = "ics",
            AllowedHosts = ["feeds.example.com"]
        };

        var effective = EffectiveProviderConfig.Resolve(stored, record);
        Assert.IsTrue(effective.IsUsable, "the configured URL is allowed");
        return effective.Account;
    }

    private static IcsProviderService Service(AccountInfo account, HttpMessageHandler handler)
    {
        var registry = new IAccountRegistryCreateExpectations();
        registry.Setups.GetAccountAsync(account.Id).ReturnValue(Task.FromResult<AccountInfo?>(account));
        return new IcsProviderService(NullLogger<IcsProviderService>.Instance, registry.Instance(),
            new FakeHttpClientFactory(handler));
    }

    [TestMethod]
    public async Task ARedirectToAHostTheRecordDoesNotAllow_IsRefused_BeforeTheRequest()
    {
        var handler = new MapHandler(new()
        {
            ["https://feeds.example.com/cal.ics"] = () => Redirect("https://internal.example.net/secret.ics"),
            ["https://internal.example.net/secret.ics"] = Ok
        });
        var service = Service(LinkedAccount("https://feeds.example.com/cal.ics"), handler);

        var ex = await Assert.ThrowsExactlyAsync<ProviderOperationException>(() => service.GetCalendarEventsAsync("acc-ics"));

        StringAssert.Contains(ex.Message, "internal.example.net");
        CollectionAssert.DoesNotContain(handler.Requested, "https://internal.example.net/secret.ics",
            "the disallowed host is never contacted");
    }

    [TestMethod]
    public async Task ARedirectWithinTheAllowedHost_IsFollowed()
    {
        var handler = new MapHandler(new()
        {
            ["https://feeds.example.com/cal.ics"] = () => Redirect("https://feeds.example.com/v2/cal.ics"),
            ["https://feeds.example.com/v2/cal.ics"] = Ok
        });
        var service = Service(LinkedAccount("https://feeds.example.com/cal.ics"), handler);

        var events = await service.GetCalendarEventsAsync("acc-ics");

        Assert.IsEmpty(events);
        Assert.HasCount(2, handler.Requested);
    }

    [TestMethod]
    public async Task AnAccountWithoutARecord_FollowsRedirectsToOtherHosts()
    {
        // Inline accounts are the administrator's own; only the network guard applies to them.
        var account = TestData.CreateAccount(id: "acc-ics", provider: "ics",
            providerConfig: new() { ["icsUrl"] = "https://a.example.com/cal.ics" });
        var handler = new MapHandler(new()
        {
            ["https://a.example.com/cal.ics"] = () => Redirect("https://b.example.org/cal.ics"),
            ["https://b.example.org/cal.ics"] = Ok
        });

        await Service(account, handler).GetCalendarEventsAsync("acc-ics");

        Assert.HasCount(2, handler.Requested);
    }

    [TestMethod]
    public async Task ARedirectFromHttpsToHttp_IsRefused()
    {
        var account = TestData.CreateAccount(id: "acc-ics", provider: "ics",
            providerConfig: new() { ["icsUrl"] = "https://a.example.com/cal.ics" });
        var handler = new MapHandler(new()
        {
            ["https://a.example.com/cal.ics"] = () => Redirect("http://a.example.com/cal.ics"),
            ["http://a.example.com/cal.ics"] = Ok
        });

        await Assert.ThrowsExactlyAsync<ProviderOperationException>(
            () => Service(account, handler).GetCalendarEventsAsync("acc-ics"));
        Assert.HasCount(1, handler.Requested);
    }

    [TestMethod]
    public async Task ARedirectLoop_StopsAfterTheLimit()
    {
        var account = TestData.CreateAccount(id: "acc-ics", provider: "ics",
            providerConfig: new() { ["icsUrl"] = "https://a.example.com/cal.ics" });
        var handler = new MapHandler(new()
        {
            ["https://a.example.com/cal.ics"] = () => Redirect("https://a.example.com/cal.ics")
        });

        await Assert.ThrowsExactlyAsync<ProviderOperationException>(
            () => Service(account, handler).GetCalendarEventsAsync("acc-ics"));
        Assert.HasCount(IcsProviderService.MaxRedirects + 1, handler.Requested);
    }
}
