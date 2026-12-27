using System.Text.Json;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Adjutant.Core.Tools;
using Adjutant.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using Rocks;

namespace Adjutant.Tests.Tools;

/// <summary>
/// flag_email, and isFlagged / flaggedOnly on the email read tools.
/// </summary>
[TestClass]
public class EmailFlagToolsTests
{
    private static readonly EmailMessage Flagged = new() { Id = "e1", AccountId = "acc-1", IsFlagged = true };

    private static (IAccountRegistry Registry, IProviderServiceFactory Factory) Wire(
        IProviderServiceCreateExpectations provExp, AccountPermissions? permissions = null)
    {
        var regExp = new IAccountRegistryCreateExpectations();
        regExp.Setups.GetAccountAsync("acc-1").ReturnValue(Task.FromResult<AccountInfo?>(
            TestData.CreateAccount(id: "acc-1", permissions: permissions)));
        var factExp = new IProviderServiceFactoryCreateExpectations();
        factExp.Setups.GetProvider("microsoft365").ReturnValue(provExp.Instance());
        return (regExp.Instance(), factExp.Instance());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task FlagEmail_SetsTheFlag(bool isFlagged)
    {
        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.SetEmailFlagAsync("acc-1", "e1", isFlagged, Arg.Any<CancellationToken>())
            .ReturnValue(Task.CompletedTask);
        var (registry, factory) = Wire(provExp);

        var result = await new FlagEmailTool(registry, factory, NullLogger<FlagEmailTool>.Instance)
            .FlagEmail("acc-1", "e1", isFlagged);

        var root = JsonDocument.Parse(result).RootElement;
        Assert.IsTrue(root.GetProperty("success").GetBoolean());
        Assert.AreEqual(isFlagged, root.GetProperty("isFlagged").GetBoolean());
        provExp.Verify();
    }

    [TestMethod]
    [DataRow("", "e1", "accountId is required")]
    [DataRow("acc-1", "", "emailId is required")]
    public async Task FlagEmail_RequiresIds(string accountId, string emailId, string expected)
    {
        var tool = new FlagEmailTool(new IAccountRegistryCreateExpectations().Instance(),
            new IProviderServiceFactoryCreateExpectations().Instance(), NullLogger<FlagEmailTool>.Instance);

        var ex = await Assert.ThrowsExactlyAsync<McpException>(() => tool.FlagEmail(accountId, emailId, true));

        Assert.AreEqual(expected, ex.Message);
    }

    [TestMethod]
    public async Task FlagEmail_NeedsEmailRead()
    {
        var (registry, factory) = Wire(new IProviderServiceCreateExpectations(),
            AccountPermissions.None.With(AccountPermission.EmailSend, true));

        var ex = await Assert.ThrowsExactlyAsync<McpException>(() =>
            new FlagEmailTool(registry, factory, NullLogger<FlagEmailTool>.Instance).FlagEmail("acc-1", "e1", true));

        StringAssert.Contains(ex.Message, "does not permit reading email");
    }

    [TestMethod]
    public async Task GetEmails_PassesFlaggedOnlyAndReportsIsFlagged()
    {
        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.GetEmailsAsync("acc-1", Arg.Any<int>(), false, Arg.Any<string?>(), true, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ReturnValue(Task.FromResult<IEnumerable<EmailMessage>>([Flagged]));
        var (registry, factory) = Wire(provExp);

        var result = await new GetEmailsTool(registry, factory, NullLogger<GetEmailsTool>.Instance)
            .GetEmails("acc-1", flaggedOnly: true);

        Assert.IsTrue(JsonDocument.Parse(result).RootElement.GetProperty("emails")[0].GetProperty("isFlagged").GetBoolean());
        provExp.Verify();
    }

    [TestMethod]
    public async Task SearchEmails_PassesFlaggedOnlyAndReportsIsFlagged()
    {
        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.SearchEmailsAsync("acc-1", "x", Arg.Any<int>(), Arg.Any<DateTime?>(), Arg.Any<DateTime?>(),
                Arg.Any<string?>(), true, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ReturnValue(Task.FromResult<IEnumerable<EmailMessage>>([Flagged]));
        var (registry, factory) = Wire(provExp);

        var result = await new SearchEmailsTool(registry, factory, NullLogger<SearchEmailsTool>.Instance)
            .SearchEmails("x", "acc-1", flaggedOnly: true);

        Assert.IsTrue(JsonDocument.Parse(result).RootElement.GetProperty("emails")[0].GetProperty("isFlagged").GetBoolean());
        provExp.Verify();
    }

    [TestMethod]
    public async Task GetEmailDetails_ReportsIsFlagged()
    {
        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.GetEmailDetailsAsync("acc-1", "e1", Arg.Any<CancellationToken>())
            .ReturnValue(Task.FromResult<EmailMessage?>(Flagged));
        var (registry, factory) = Wire(provExp);

        var result = await new GetEmailDetailsTool(registry, factory, NullLogger<GetEmailDetailsTool>.Instance)
            .GetEmailDetails("acc-1", "e1");

        Assert.IsTrue(JsonDocument.Parse(result).RootElement.GetProperty("isFlagged").GetBoolean());
    }
}
