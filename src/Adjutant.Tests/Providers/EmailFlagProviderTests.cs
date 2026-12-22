using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Services;
using Adjutant.Tests.Helpers;
using MailKit.Search;
using Microsoft.Extensions.Logging.Abstractions;
using Rocks;

namespace Adjutant.Tests.Providers;

/// <summary>
/// How the Gmail, IMAP and JSON providers read, filter and set flags. Graph and EWS have
/// their own test classes.
/// </summary>
[TestClass]
public class EmailFlagProviderTests
{
    [TestMethod]
    public void Gmail_Queries()
    {
        Assert.IsNull(GoogleProviderService.BuildListQuery(false, false));
        Assert.AreEqual("is:unread", GoogleProviderService.BuildListQuery(true, false));
        Assert.AreEqual("is:starred", GoogleProviderService.BuildListQuery(false, true));
        Assert.AreEqual("is:unread is:starred", GoogleProviderService.BuildListQuery(true, true));
        Assert.AreEqual("a OR b", GoogleProviderService.BuildSearchQuery("a OR b", false));
        Assert.AreEqual("(a OR b) is:starred", GoogleProviderService.BuildSearchQuery("a OR b", true));
    }

    [TestMethod]
    public void Gmail_StarsByLabel()
    {
        var star = GoogleProviderService.BuildFlagRequest(true);
        CollectionAssert.AreEqual(new[] { "STARRED" }, star.AddLabelIds.ToArray());
        Assert.IsNull(star.RemoveLabelIds);

        var unstar = GoogleProviderService.BuildFlagRequest(false);
        CollectionAssert.AreEqual(new[] { "STARRED" }, unstar.RemoveLabelIds.ToArray());
        Assert.IsNull(unstar.AddLabelIds);
    }

    [TestMethod]
    public void Imap_ListQueries()
    {
        Assert.AreEqual(SearchTerm.All, ImapProviderService.BuildListQuery(false, false).Term);
        Assert.AreEqual(SearchTerm.NotSeen, ImapProviderService.BuildListQuery(true, false).Term);
        Assert.AreEqual(SearchTerm.Flagged, ImapProviderService.BuildListQuery(false, true).Term);
        var both = (BinarySearchQuery)ImapProviderService.BuildListQuery(true, true);
        Assert.AreEqual(SearchTerm.And, both.Term);
        Assert.AreEqual(SearchTerm.NotSeen, both.Left.Term);
        Assert.AreEqual(SearchTerm.Flagged, both.Right.Term);
    }

    [TestMethod]
    public async Task Json_ReadsAndFiltersTheGraphFlag()
    {
        var path = Path.Combine(Path.GetTempPath(), $"adjutant-flag-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, """
            [{"id":"1","subject":"plan a","isRead":true,"receivedDateTime":"2026-12-01T00:00:00Z","flag":{"flagStatus":"flagged"}},
             {"id":"2","subject":"plan b","isRead":false,"receivedDateTime":"2026-12-02T00:00:00Z","flag":{"flagStatus":"complete"}},
             {"id":"3","subject":"plan c","isRead":false,"receivedDateTime":"2026-12-03T00:00:00Z","flag":"flagged"},
             {"id":"4","subject":"plan d","isRead":false,"receivedDateTime":"2026-12-04T00:00:00Z","flag":null},
             {"id":"5","subject":"other","isRead":false,"receivedDateTime":"2026-12-05T00:00:00Z","flag":{"flagStatus":"flagged"}}]
            """);
        try
        {
            var account = TestData.CreateAccount(id: "json", provider: "json", domains: [],
                providerConfig: new() { ["source"] = "local", ["emailsFilePath"] = path });
            var regExp = new IAccountRegistryCreateExpectations();
            regExp.Setups.GetAccountAsync("json").ReturnValue(Task.FromResult<AccountInfo?>(account)).ExpectedCallCount(4);
            var provider = new JsonCalendarProviderService(NullLogger<JsonCalendarProviderService>.Instance,
                regExp.Instance(), new IM365AuthenticationServiceCreateExpectations().Instance(),
                httpClientFactory: null!);

            static string[] Ids(IEnumerable<EmailMessage> emails) => emails.Select(e => e.Id).ToArray();
            CollectionAssert.AreEqual(new[] { "5", "1" }, Ids((await provider.GetEmailsAsync("json")).Where(e => e.IsFlagged)));
            CollectionAssert.AreEqual(new[] { "5", "1" }, Ids(await provider.GetEmailsAsync("json", flaggedOnly: true)));
            CollectionAssert.AreEqual(new[] { "5" }, Ids(await provider.GetEmailsAsync("json", unreadOnly: true, flaggedOnly: true)));
            CollectionAssert.AreEqual(new[] { "1" }, Ids(await provider.SearchEmailsAsync("json", "plan", flaggedOnly: true)));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
