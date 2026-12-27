using System.Net;
using System.Text;
using System.Text.Json;
using Adjutant.Core.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Graph;
using Microsoft.Graph.Models;

namespace Adjutant.Tests.Providers;

/// <summary>
/// The requests that read and set Outlook pins on Microsoft Graph.
/// </summary>
[TestClass]
public class GraphMailPinsTests
{
    private sealed class Handler(HttpStatusCode status, params string[] responses) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(responses[Requests.Count - 1], Encoding.UTF8, "application/json")
            };
        }
    }

    private static GraphServiceClient Client(Handler handler) =>
        new(new HttpClient(handler), new BearerTokenAuthenticationProvider("token"));

    private static Dictionary<string, JsonElement> PatchedProperties(Handler handler)
    {
        var (method, uri, body) = handler.Requests.Single();
        Assert.AreEqual(HttpMethod.Patch, method);
        StringAssert.EndsWith(uri.AbsolutePath, "/me/messages/m1");
        var root = JsonDocument.Parse(body!).RootElement;
        return root.GetProperty("singleValueExtendedProperties").EnumerateArray()
            .ToDictionary(p => p.GetProperty("id").GetString()!, p => p.GetProperty("value"));
    }

    [TestMethod]
    public async Task Pin_SetsBothPropertiesToThePinnedDate()
    {
        var handler = new Handler(HttpStatusCode.OK, """{"id":"m1"}""");

        await GraphMailPins.SetAsync(Client(handler), "m1", true, CancellationToken.None);

        var properties = PatchedProperties(handler);
        Assert.AreEqual("4500-09-01T00:00:00Z", properties["SystemTime 0x0F01"].GetString());
        Assert.AreEqual("4500-09-01T00:00:00Z", properties["SystemTime 0x0F02"].GetString());
    }

    [TestMethod]
    public async Task Unpin_SendsAnExplicitNullToDeleteTheProperty()
    {
        var handler = new Handler(HttpStatusCode.OK, """{"id":"m1"}""");

        await GraphMailPins.SetAsync(Client(handler), "m1", false, CancellationToken.None);

        var properties = PatchedProperties(handler);
        Assert.AreEqual(JsonValueKind.Null, properties["SystemTime 0x0F02"].ValueKind);
        Assert.IsTrue(properties["SystemTime 0x0F01"].GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(-5));
    }

    [TestMethod]
    [DataRow("4500-09-01T00:00:00Z", true)]
    [DataRow("2026-12-27T01:02:06Z", false, DisplayName = "An unpinned message reads as its received time")]
    [DataRow("rRzixG+WdUCIj4XEp9JR6w==", false, DisplayName = "Not a date")]
    [DataRow(null, false)]
    public void IsPinned_ComparesTheDate(string? value, bool expected) =>
        Assert.AreEqual(expected, GraphMailPins.IsPinned(new Message
        {
            SingleValueExtendedProperties = [new() { Id = "SystemTime 0xf02", Value = value }]
        }));

    [TestMethod]
    public void IsPinned_FalseWithoutTheProperty() => Assert.IsFalse(GraphMailPins.IsPinned(new Message()));

    [TestMethod]
    public void ListFilter_CombinesPinnedWithTheOthersAfterTheSortProperty()
    {
        var pinned = GraphMailFlags.ListFilter(false, false, pinnedOnly: true)!;
        Assert.AreEqual("receivedDateTime ge 1900-01-01T00:00:00Z and " + GraphMailPins.Filter, pinned);
        Assert.AreEqual(pinned + " and flag/flagStatus eq 'flagged' and isRead eq false",
            GraphMailFlags.ListFilter(true, true, pinnedOnly: true));
    }

    [TestMethod]
    [DataRow(null, "/me/messages")]
    [DataRow("inbox", "/me/mailFolders/inbox/messages")]
    public async Task GetPinnedIds_ReadsEveryPageOfTheScope(string? folder, string path)
    {
        var handler = new Handler(HttpStatusCode.OK,
            """{"value":[{"id":"a"}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/me/messages?$skip=1"}""",
            """{"value":[{"id":"b"}]}""");

        var ids = await GraphMailPins.GetPinnedIdsAsync(Client(handler), folder, CancellationToken.None);

        CollectionAssert.AreEquivalent(new[] { "a", "b" }, ids.ToArray());
        StringAssert.EndsWith(handler.Requests[0].Uri.AbsolutePath, path);
        StringAssert.Contains(Uri.UnescapeDataString(handler.Requests[0].Uri.Query), GraphMailPins.Filter);
        Assert.AreEqual(2, handler.Requests.Count);
    }

    [TestMethod]
    public async Task TryGetPinnedIds_GivesNullWhenGraphRefuses()
    {
        var handler = new Handler(HttpStatusCode.BadRequest, """{"error":{"code":"ErrorInvalidUrlQueryFilter","message":"no"}}""");

        Assert.IsNull(await GraphMailPins.TryGetPinnedIdsAsync(
            Client(handler), null, NullLogger.Instance, CancellationToken.None));
    }
}
