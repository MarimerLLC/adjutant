using System.Text.Json;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Adjutant.Core.Tools;
using Adjutant.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using Rocks;

namespace Adjutant.Tests.Tools;

[TestClass]
public class GetContextualEmailSummaryToolTests
{
    [TestMethod]
    public async Task GetContextualEmailSummary_NoAccounts_ReturnsEmptyWithWarning()
    {
        var regExp = new IAccountRegistryCreateExpectations();
        regExp.Setups.GetEnabledAccounts().ReturnValue([]);

        var factExp = new IProviderServiceFactoryCreateExpectations();
        var tool = new GetContextualEmailSummaryTool(regExp.Instance(), factExp.Instance(),
            NullLogger<GetContextualEmailSummaryTool>.Instance);

        var result = await tool.GetContextualEmailSummary(topics: "invoice");

        // Same shape as the existing "no emails found" payload.
        NoAccountsAssert.IsEmptyWithWarning(result, resultProperty: null);
        using var doc = JsonDocument.Parse(result);
        Assert.AreEqual("No emails found matching criteria", doc.RootElement.GetProperty("message").GetString());
        Assert.AreEqual(0, doc.RootElement.GetProperty("accountsSearched").GetInt32());
        Assert.AreEqual("invoice", doc.RootElement.GetProperty("searchKeywords")[0].GetString());
        regExp.Verify();
        factExp.Verify();
    }

    [TestMethod]
    public async Task GetContextualEmailSummary_NoEmails_ReturnsMessage()
    {
        var account = TestData.CreateAccount(id: "acc-1", provider: "microsoft365");

        var regExp = new IAccountRegistryCreateExpectations();
        regExp.Setups.GetEnabledAccounts().ReturnValue([account]);

        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.GetEmailsAsync("acc-1", Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ReturnValue(Task.FromResult<IEnumerable<EmailMessage>>([]));

        var factExp = new IProviderServiceFactoryCreateExpectations();
        factExp.Setups.GetProvider("microsoft365").ReturnValue(provExp.Instance());

        var tool = new GetContextualEmailSummaryTool(regExp.Instance(), factExp.Instance(),
            NullLogger<GetContextualEmailSummaryTool>.Instance);

        var result = await tool.GetContextualEmailSummary();
        var doc = JsonDocument.Parse(result);

        Assert.IsTrue(doc.RootElement.GetProperty("message").GetString()!.Contains("No emails found"));

        regExp.Verify();
        factExp.Verify();
        provExp.Verify();
    }

    [TestMethod]
    public async Task GetContextualEmailSummary_WithEmails_ReturnsSummary()
    {
        var account = TestData.CreateAccount(id: "acc-1", provider: "microsoft365", domains: ["work.com"]);
        var emails = new List<EmailMessage>
        {
            new()
            {
                Id = "e1", AccountId = "acc-1", Subject = "Meeting tomorrow",
                From = "boss@work.com", ReceivedDateTime = DateTime.UtcNow
            },
            new()
            {
                Id = "e2", AccountId = "acc-1", Subject = "Project update",
                From = "team@work.com", ReceivedDateTime = DateTime.UtcNow, IsRead = true
            }
        };

        var regExp = new IAccountRegistryCreateExpectations();
        regExp.Setups.GetEnabledAccounts().ReturnValue([account]);

        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.GetEmailsAsync("acc-1", Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ReturnValue(Task.FromResult<IEnumerable<EmailMessage>>(emails));

        var factExp = new IProviderServiceFactoryCreateExpectations();
        factExp.Setups.GetProvider("microsoft365").ReturnValue(provExp.Instance());

        var tool = new GetContextualEmailSummaryTool(regExp.Instance(), factExp.Instance(),
            NullLogger<GetContextualEmailSummaryTool>.Instance);

        var result = await tool.GetContextualEmailSummary();
        var doc = JsonDocument.Parse(result);

        Assert.AreEqual(2, doc.RootElement.GetProperty("totalEmails").GetInt32());
        Assert.AreEqual(1, doc.RootElement.GetProperty("accountsSearched").GetInt32());
        Assert.IsTrue(doc.RootElement.TryGetProperty("topicClusters", out _));
        Assert.IsTrue(doc.RootElement.TryGetProperty("personaContexts", out _));

        regExp.Verify();
        factExp.Verify();
        provExp.Verify();
    }

    [TestMethod]
    public async Task GetContextualEmailSummary_FailedAccount_ReportedInWarnings()
    {
        var okAccount = TestData.CreateAccount(id: "acc-ok", provider: "microsoft365", domains: ["work.com"]);
        var staleAccount = TestData.CreateAccount(id: "acc-stale", provider: "google");
        var emails = new List<EmailMessage>
        {
            new()
            {
                Id = "e1", AccountId = "acc-ok", Subject = "Meeting tomorrow",
                From = "boss@work.com", ReceivedDateTime = DateTime.UtcNow
            }
        };

        var regExp = new IAccountRegistryCreateExpectations();
        regExp.Setups.GetEnabledAccounts().ReturnValue([okAccount, staleAccount]);

        var okProvExp = new IProviderServiceCreateExpectations();
        okProvExp.Setups.GetEmailsAsync("acc-ok", Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ReturnValue(Task.FromResult<IEnumerable<EmailMessage>>(emails));

        var staleProvExp = new IProviderServiceCreateExpectations();
        staleProvExp.Setups.GetEmailsAsync("acc-stale", Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ReturnValue(Task.FromException<IEnumerable<EmailMessage>>(new AccountAuthenticationRequiredException("acc-stale")));

        var factExp = new IProviderServiceFactoryCreateExpectations();
        factExp.Setups.GetProvider("microsoft365").ReturnValue(okProvExp.Instance());
        factExp.Setups.GetProvider("google").ReturnValue(staleProvExp.Instance());

        var tool = new GetContextualEmailSummaryTool(regExp.Instance(), factExp.Instance(),
            NullLogger<GetContextualEmailSummaryTool>.Instance);

        var doc = JsonDocument.Parse(await tool.GetContextualEmailSummary());

        Assert.AreEqual(1, doc.RootElement.GetProperty("totalEmails").GetInt32());
        var warnings = doc.RootElement.GetProperty("warnings");
        Assert.AreEqual(1, warnings.GetArrayLength());
        Assert.AreEqual("acc-stale", warnings[0].GetProperty("accountId").GetString());
        StringAssert.Contains(warnings[0].GetProperty("error").GetString(), "requires re-authentication");
    }

    [TestMethod]
    public async Task GetContextualEmailSummary_NoEmailsBecauseAccountFailed_ReportsWarning()
    {
        // "No emails found" must not hide that the only account couldn't be read at all.
        var account = TestData.CreateAccount(id: "acc-1", provider: "microsoft365");

        var regExp = new IAccountRegistryCreateExpectations();
        regExp.Setups.GetEnabledAccounts().ReturnValue([account]);

        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.GetEmailsAsync("acc-1", Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ReturnValue(Task.FromException<IEnumerable<EmailMessage>>(new AccountAuthenticationRequiredException("acc-1")));

        var factExp = new IProviderServiceFactoryCreateExpectations();
        factExp.Setups.GetProvider("microsoft365").ReturnValue(provExp.Instance());

        var tool = new GetContextualEmailSummaryTool(regExp.Instance(), factExp.Instance(),
            NullLogger<GetContextualEmailSummaryTool>.Instance);

        var doc = JsonDocument.Parse(await tool.GetContextualEmailSummary());

        Assert.AreEqual("No emails found matching criteria", doc.RootElement.GetProperty("message").GetString());
        var warnings = doc.RootElement.GetProperty("warnings");
        Assert.AreEqual(1, warnings.GetArrayLength());
        Assert.AreEqual("acc-1", warnings[0].GetProperty("accountId").GetString());
    }

    [TestMethod]
    public async Task GetContextualEmailSummary_Topics_SearchesEachKeywordAndMergesResults()
    {
        // IMAP and JSON accounts search for the literal text, so "invoice OR budget" found nothing.
        var both = Email("both", "Invoice for the budget");
        var (tool, verify) = SearchTool(
            ("invoice", [both, Email("e1", "Invoice 7")]),
            ("budget", [both, Email("e2", "Budget 2027")]));

        var doc = JsonDocument.Parse(await tool.GetContextualEmailSummary(topics: "invoice, budget, Invoice"));

        Assert.AreEqual(3, doc.RootElement.GetProperty("totalEmails").GetInt32());
        CollectionAssert.AreEqual(new[] { "invoice", "budget" },
            doc.RootElement.GetProperty("searchKeywords").EnumerateArray().Select(k => k.GetString()).ToArray());
        verify();
    }

    [TestMethod]
    public async Task GetContextualEmailSummary_TopicsWithUnreadOnly_LeavesOutReadEmails()
    {
        var (tool, verify) = SearchTool(
            ("invoice", [Email("read", "Invoice 7", isRead: true), Email("unread", "Invoice 8")]));

        var doc = JsonDocument.Parse(await tool.GetContextualEmailSummary(topics: "invoice", unreadOnly: true));

        Assert.AreEqual(1, doc.RootElement.GetProperty("totalEmails").GetInt32());
        var sample = doc.RootElement.GetProperty("topicClusters")[0].GetProperty("sampleEmails")[0];
        Assert.AreEqual("unread", sample.GetProperty("id").GetString());
        verify();
    }

    [TestMethod]
    // Parts of words don't count: "three" has "hr", "automatically" has "call", "residue" has "due".
    [DataRow("Three seats left", "Other/General")]
    [DataRow("Backups run automatically", "Other/General")]
    [DataRow("Residue test", "Other/General")]
    [DataRow("Worked 24 hrs", "Other/General")]
    [DataRow("HR: new form", "HR/Admin")]
    [DataRow("Two meetings on Friday", "Meeting/Calendar")]
    [DataRow("Visit scheduled", "Meeting/Calendar")]
    [DataRow("Please follow-up", "Action Required")]
    [DataRow("invoice_2026.pdf", "Financial")]
    [DataRow("Our policies", "HR/Admin")]
    // The keyword under test is a phrase of the caller's own.
    [DataRow("Notes on road  works", "Custom: road work")]
    [DataRow("Broad workshop", "Other/General")]
    public async Task GetContextualEmailSummary_GroupsByWholeWords(string subject, string expectedTopic)
    {
        var (tool, _) = SearchTool(("road work", [Email("e1", subject)]));

        var doc = JsonDocument.Parse(await tool.GetContextualEmailSummary(topics: "road work"));

        var clusters = doc.RootElement.GetProperty("topicClusters");
        Assert.AreEqual(1, clusters.GetArrayLength());
        Assert.AreEqual(expectedTopic, clusters[0].GetProperty("topic").GetString());
    }

    private static EmailMessage Email(string id, string subject, bool isRead = false) => new()
    {
        Id = id, AccountId = "acc-1", Subject = subject, From = "a@other.com",
        ReceivedDateTime = DateTime.UtcNow, IsRead = isRead
    };

    /// <summary>A tool over one account whose provider answers exactly the given searches.</summary>
    private static (GetContextualEmailSummaryTool Tool, Action Verify) SearchTool(
        params (string Query, EmailMessage[] Results)[] searches)
    {
        var regExp = new IAccountRegistryCreateExpectations();
        regExp.Setups.GetEnabledAccounts().ReturnValue([TestData.CreateAccount(id: "acc-1", provider: "imap")]);

        var provExp = new IProviderServiceCreateExpectations();
        foreach (var (query, results) in searches)
        {
            provExp.Setups.SearchEmailsAsync("acc-1", query, Arg.Any<int>(), Arg.Any<DateTime?>(), Arg.Any<DateTime?>(),
                    Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .ReturnValue(Task.FromResult<IEnumerable<EmailMessage>>(results));
        }

        var factExp = new IProviderServiceFactoryCreateExpectations();
        factExp.Setups.GetProvider("imap").ReturnValue(provExp.Instance());

        return (new GetContextualEmailSummaryTool(regExp.Instance(), factExp.Instance(),
            NullLogger<GetContextualEmailSummaryTool>.Instance), provExp.Verify);
    }
}
