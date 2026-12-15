using System.Net;
using System.Text;
using System.Text.Json;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Microsoft.Graph;

namespace Adjutant.Tests.Providers;

/// <summary>
/// The JSON that the Graph draft operations send. Kiota serializes any property that was
/// assigned, even to null, and Graph rejects a null such as <c>"ccRecipients": null</c> with
/// UnableToDeserializePostBody, so no request body may carry a null property.
/// </summary>
[TestClass]
public class GraphMailDraftsRequestTests
{
    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add((request.Method, path, body));

            // Every message the fake returns is a draft with a link and a recipient.
            const string message = """
                {"id":"m1","isDraft":true,"webLink":"https://outlook.office.com/m1","conversationId":"c1",
                 "categories":["Adjutant","Blue"],"toRecipients":[{"emailAddress":{"address":"a@example.com"}}],
                 "body":{"contentType":"html","content":"<html><body><div>quoted</div></body></html>"}}
                """;
            var status = request.Method == HttpMethod.Post && path.EndsWith("/send") ? HttpStatusCode.Accepted
                : request.Method == HttpMethod.Delete ? HttpStatusCode.NoContent
                : HttpStatusCode.OK;
            var response = new HttpResponseMessage(status);
            if (status == HttpStatusCode.OK)
                response.Content = new StringContent(
                    path.EndsWith("/attachments") ? """{"value":[]}""" : message, Encoding.UTF8, "application/json");
            return response;
        }
    }

    private static (GraphServiceClient Graph, CapturingHandler Handler) Client()
    {
        var handler = new CapturingHandler();
        var graph = new GraphServiceClient(new HttpClient(handler), new BearerTokenAuthenticationProvider("token"));
        return (graph, handler);
    }

    private static void AssertNoNullProperties(CapturingHandler handler)
    {
        var bodies = handler.Requests.Where(r => !string.IsNullOrEmpty(r.Body)).ToList();
        Assert.IsTrue(bodies.Count > 0, "expected at least one request body");
        foreach (var (method, path, body) in bodies)
            AssertNoNulls(JsonDocument.Parse(body!).RootElement, $"{method} {path}: {body}");
    }

    private static void AssertNoNulls(JsonElement element, string context)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    Assert.AreNotEqual(JsonValueKind.Null, property.Value.ValueKind, $"'{property.Name}' is null in {context}");
                    AssertNoNulls(property.Value, context);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    AssertNoNulls(item, context);
                break;
        }
    }

    [TestMethod]
    public async Task Create_WithOnlyTo_SendsNoNullProperties()
    {
        var (graph, handler) = Client();

        var result = await GraphMailDrafts.CreateAsync(graph,
            new DraftContent { To = ["a@example.com"], Subject = "Hi", Body = "<p>x</p>", BodyFormat = "html" },
            CancellationToken.None);

        AssertNoNullProperties(handler);
        Assert.AreEqual("m1", result.DraftId);
        Assert.AreEqual("https://outlook.office.com/m1", result.WebLink);
        var body = handler.Requests.Single(r => r.Method == HttpMethod.Post).Body!;
        StringAssert.DoesNotMatch(body, new System.Text.RegularExpressions.Regex("ccRecipients|bccRecipients|categories"));
    }

    [TestMethod]
    public async Task Create_WithEverything_SendsNoNullProperties()
    {
        var (graph, handler) = Client();

        await GraphMailDrafts.CreateAsync(graph, new DraftContent
        {
            To = ["a@example.com"],
            Cc = ["b@example.com"],
            Bcc = ["c@example.com"],
            Subject = "Hi",
            Body = "x",
            BodyFormat = "text",
            Marker = "Adjutant",
            Attachments = [new OutboundEmailAttachment { Name = "a.txt", Base64Content = Convert.ToBase64String([65]) }]
        }, CancellationToken.None);

        AssertNoNullProperties(handler);
        var body = handler.Requests.Single(r => r.Method == HttpMethod.Post).Body!;
        StringAssert.Contains(body, "bccRecipients");
        StringAssert.Contains(body, "Adjutant");
    }

    [TestMethod]
    [DataRow(DraftResponseKind.Reply)]
    [DataRow(DraftResponseKind.ReplyAll)]
    [DataRow(DraftResponseKind.Forward)]
    public async Task CreateResponse_SendsNoNullProperties(DraftResponseKind kind)
    {
        var (graph, handler) = Client();

        await GraphMailDrafts.CreateResponseAsync(graph, "orig-1", kind,
            new DraftContent { Body = "<p>Thanks</p>", BodyFormat = "html", To = ["d@example.com"], Marker = "Adjutant" },
            includeOriginalAttachments: false, CancellationToken.None);

        AssertNoNullProperties(handler);
        var patch = JsonDocument.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Patch).Body!).RootElement;
        StringAssert.Contains(patch.GetProperty("body").GetProperty("content").GetString(), "<p>Thanks</p>");
    }

    [TestMethod]
    public async Task Update_SubjectOnly_SendsOnlyTheSubject()
    {
        var (graph, handler) = Client();

        await GraphMailDrafts.UpdateAsync(graph, "m1", new DraftContent { Subject = "New" }, CancellationToken.None);

        AssertNoNullProperties(handler);
        var patch = JsonDocument.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Patch).Body!).RootElement;
        var names = patch.EnumerateObject().Select(p => p.Name).Where(n => !n.StartsWith('@')).ToList();
        CollectionAssert.AreEqual(new[] { "subject" }, names);
    }

    [TestMethod]
    public async Task Send_StripsTheMarker_WithoutNullProperties()
    {
        var (graph, handler) = Client();

        await GraphMailDrafts.SendAsync(graph, "m1", "Adjutant", CancellationToken.None);

        AssertNoNullProperties(handler);
        var patch = handler.Requests.Single(r => r.Method == HttpMethod.Patch).Body!;
        StringAssert.Contains(patch, "Blue");
        Assert.IsFalse(patch.Contains("Adjutant"), patch);
        Assert.IsTrue(handler.Requests.Any(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/send")));
    }
}
