using System.Net;
using System.Text;
using System.Text.Json;
using Adjutant.Core.Providers;
using Microsoft.Graph;
using Microsoft.Graph.Models;

namespace Adjutant.Tests.Providers;

/// <summary>
/// The requests that read and set follow-up flags on Microsoft Graph.
/// </summary>
[TestClass]
public class GraphMailFlagsTests
{
    private const string SecondPage = "https://graph.microsoft.com/v1.0/me/messages?$skiptoken=p2";

    private sealed class Handler(string response) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json")
            };
        }
    }

    private static GraphServiceClient Client(Handler handler) =>
        new(new HttpClient(handler), new BearerTokenAuthenticationProvider("token"));

    private static Message Mail(string id, FollowupFlagStatus? status, int day = 1) => new()
    {
        Id = id,
        ReceivedDateTime = new DateTimeOffset(2026, 12, day, 12, 0, 0, TimeSpan.Zero),
        Flag = status is null ? null : new FollowupFlag { FlagStatus = status }
    };

    [TestMethod]
    [DataRow(true, "flagged")]
    [DataRow(false, "notFlagged")]
    public async Task Set_PatchesOnlyTheFlagStatus(bool isFlagged, string expected)
    {
        var handler = new Handler("""{"id":"m1"}""");

        await GraphMailFlags.SetAsync(Client(handler), "m1", isFlagged, CancellationToken.None);

        var (method, uri, body) = handler.Requests.Single();
        Assert.AreEqual(HttpMethod.Patch, method);
        StringAssert.EndsWith(uri.AbsolutePath, "/me/messages/m1");
        var root = JsonDocument.Parse(body!).RootElement;
        Assert.AreEqual(expected, root.GetProperty("flag").GetProperty("flagStatus").GetString());
        Assert.IsFalse(root.EnumerateObject().Any(p => p.Value.ValueKind == JsonValueKind.Null), body);
        Assert.IsFalse(root.TryGetProperty("isRead", out _), body);
    }

    [TestMethod]
    [DataRow(FollowupFlagStatus.Flagged, true)]
    [DataRow(FollowupFlagStatus.Complete, false)]
    [DataRow(FollowupFlagStatus.NotFlagged, false)]
    [DataRow(null, false)]
    public void IsFlagged_OnlyForAnOpenFlag(FollowupFlagStatus? status, bool expected) =>
        Assert.AreEqual(expected, GraphMailFlags.IsFlagged(Mail("m", status)));

    [TestMethod]
    public void ListFilter_PutsTheSortPropertyFirst()
    {
        Assert.IsNull(GraphMailFlags.ListFilter(false, false));
        Assert.AreEqual("isRead eq false", GraphMailFlags.ListFilter(true, false));
        StringAssert.StartsWith(GraphMailFlags.ListFilter(false, true), "receivedDateTime ge ");
        StringAssert.EndsWith(GraphMailFlags.ListFilter(false, true), "flag/flagStatus eq 'flagged'");
        StringAssert.EndsWith(GraphMailFlags.ListFilter(true, true), "flag/flagStatus eq 'flagged' and isRead eq false");
    }

    [TestMethod]
    public async Task CollectFlagged_ReadsFurtherPagesUntilTheResultsEnd()
    {
        var handler = new Handler("""
            {"value":[{"id":"m3","receivedDateTime":"2026-12-03T12:00:00Z","flag":{"flagStatus":"flagged"}},
                      {"id":"m4","receivedDateTime":"2026-12-03T12:00:00Z","flag":{"flagStatus":"notFlagged"}}]}
            """);
        var first = new MessageCollectionResponse
        {
            Value = [Mail("m1", FollowupFlagStatus.NotFlagged), Mail("m2", FollowupFlagStatus.Flagged)],
            OdataNextLink = SecondPage
        };

        var found = await GraphMailFlags.CollectAsync(Client(handler), first, 5, null, null, GraphMailFlags.IsFlagged, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "m2", "m3" }, found.Select(m => m.Id).ToArray());
        Assert.AreEqual(SecondPage, Uri.UnescapeDataString(handler.Requests.Single().Uri.ToString()));
    }

    [TestMethod]
    public async Task CollectFlagged_StopsAtCountAndAppliesTheDateRange()
    {
        var handler = new Handler("""{"value":[]}""");
        var first = new MessageCollectionResponse
        {
            Value =
            [
                Mail("late", FollowupFlagStatus.Flagged, day: 20), Mail("a", FollowupFlagStatus.Flagged, day: 10),
                Mail("b", FollowupFlagStatus.Flagged, day: 9), Mail("early", FollowupFlagStatus.Flagged, day: 1)
            ],
            OdataNextLink = SecondPage
        };
        var from = new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc);

        var two = await GraphMailFlags.CollectAsync(Client(handler), first, 2, from, to, GraphMailFlags.IsFlagged, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "a", "b" }, two.Select(m => m.Id).ToArray());
        Assert.AreEqual(0, handler.Requests.Count);
    }
}
