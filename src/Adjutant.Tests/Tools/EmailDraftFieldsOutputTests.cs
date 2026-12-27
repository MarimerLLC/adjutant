using System.Text.Json;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Adjutant.Core.Tools;
using Adjutant.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using Rocks;

namespace Adjutant.Tests.Tools;

/// <summary>
/// get_emails, search_emails and get_email_details report isDraft and draftId, so an agent can
/// find a draft (including one a person wrote) and hand its id to the draft tools.
/// </summary>
[TestClass]
public class EmailDraftFieldsOutputTests
{
    private static EmailMessage Draft() => new()
    {
        Id = "msg-7",
        AccountId = "acc-1",
        Subject = "Draft",
        IsDraft = true,
        DraftId = "r-123"
    };

    private static (IAccountRegistryCreateExpectations, IProviderServiceCreateExpectations, IProviderServiceFactoryCreateExpectations) Wire(Action<IProviderServiceCreateExpectations> setup)
    {
        var regExp = new IAccountRegistryCreateExpectations();
        regExp.Setups.GetAccountAsync("acc-1")
            .ReturnValue(Task.FromResult<AccountInfo?>(TestData.CreateAccount(id: "acc-1")));
        var provExp = new IProviderServiceCreateExpectations();
        setup(provExp);
        var factExp = new IProviderServiceFactoryCreateExpectations();
        factExp.Setups.GetProvider("microsoft365").ReturnValue(provExp.Instance());
        return (regExp, provExp, factExp);
    }

    private static void AssertDraftFields(JsonElement email, bool isDraft, string? draftId)
    {
        Assert.AreEqual(isDraft, email.GetProperty("isDraft").GetBoolean());
        if (draftId is null)
            Assert.AreEqual(JsonValueKind.Null, email.GetProperty("draftId").ValueKind);
        else
            Assert.AreEqual(draftId, email.GetProperty("draftId").GetString());
    }

    [TestMethod]
    public async Task GetEmails_ReportsDraftFields()
    {
        var (regExp, provExp, factExp) = Wire(p => p.Setups.GetEmailsAsync("acc-1", Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ReturnValue(Task.FromResult<IEnumerable<EmailMessage>>([Draft(), TestData.CreateEmail(id: "e2", accountId: "acc-1")])));

        var result = await new GetEmailsTool(regExp.Instance(), factExp.Instance(), NullLogger<GetEmailsTool>.Instance)
            .GetEmails("acc-1", folder: "drafts");

        var emails = JsonDocument.Parse(result).RootElement.GetProperty("emails").EnumerateArray().ToList();
        AssertDraftFields(emails.Single(e => e.GetProperty("id").GetString() == "msg-7"), true, "r-123");
        AssertDraftFields(emails.Single(e => e.GetProperty("id").GetString() == "e2"), false, null);
    }

    [TestMethod]
    public async Task SearchEmails_ReportsDraftFields()
    {
        var (regExp, provExp, factExp) = Wire(p => p.Setups.SearchEmailsAsync("acc-1", "draft", Arg.Any<int>(), Arg.Any<DateTime?>(), Arg.Any<DateTime?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ReturnValue(Task.FromResult<IEnumerable<EmailMessage>>([Draft()])));

        var result = await new SearchEmailsTool(regExp.Instance(), factExp.Instance(), NullLogger<SearchEmailsTool>.Instance)
            .SearchEmails("draft", "acc-1");

        var email = JsonDocument.Parse(result).RootElement.GetProperty("emails")[0];
        AssertDraftFields(email, true, "r-123");
    }

    [TestMethod]
    public async Task GetEmailDetails_ReportsDraftFields()
    {
        var (regExp, provExp, factExp) = Wire(p => p.Setups.GetEmailDetailsAsync("acc-1", "msg-7", Arg.Any<CancellationToken>())
            .ReturnValue(Task.FromResult<EmailMessage?>(Draft())));

        var result = await new GetEmailDetailsTool(regExp.Instance(), factExp.Instance(), NullLogger<GetEmailDetailsTool>.Instance)
            .GetEmailDetails("acc-1", "msg-7");

        AssertDraftFields(JsonDocument.Parse(result).RootElement, true, "r-123");
    }
}
