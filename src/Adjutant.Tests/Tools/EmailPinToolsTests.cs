using System.Text.Json;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Services;
using Adjutant.Core.Tools;
using Adjutant.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using Rocks;

namespace Adjutant.Tests.Tools;

/// <summary>
/// pin_email, isPinned / pinnedOnly on the email read tools, and emailPins on list_accounts.
/// </summary>
[TestClass]
public class EmailPinToolsTests
{
    private static readonly EmailMessage Pinned = new() { Id = "e1", AccountId = "acc-1", IsPinned = true };

    private static (IAccountRegistry Registry, IProviderServiceFactory Factory) Wire(
        IProviderServiceCreateExpectations provExp, string provider = "microsoft365", AccountPermissions? permissions = null)
    {
        var regExp = new IAccountRegistryCreateExpectations();
        regExp.Setups.GetAccountAsync("acc-1").ReturnValue(Task.FromResult<AccountInfo?>(
            TestData.CreateAccount(id: "acc-1", provider: provider, permissions: permissions)));
        var factExp = new IProviderServiceFactoryCreateExpectations();
        factExp.Setups.GetProvider(provider).ReturnValue(provExp.Instance());
        return (regExp.Instance(), factExp.Instance());
    }

    private static IAccountRegistry Enabled(params AccountInfo[] accounts)
    {
        var regExp = new IAccountRegistryCreateExpectations();
        regExp.Setups.GetEnabledAccounts().ReturnValue(accounts);
        return regExp.Instance();
    }

    private static PinEmailTool PinTool(IAccountRegistry registry, IProviderServiceFactory factory) =>
        new(registry, factory, NullLogger<PinEmailTool>.Instance);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PinEmail_SetsThePin(bool isPinned)
    {
        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.SetEmailPinAsync("acc-1", "e1", isPinned, Arg.Any<CancellationToken>())
            .ReturnValue(Task.CompletedTask);
        var (registry, factory) = Wire(provExp);

        var root = JsonDocument.Parse(await PinTool(registry, factory).PinEmail("acc-1", "e1", isPinned)).RootElement;

        Assert.IsTrue(root.GetProperty("success").GetBoolean());
        Assert.AreEqual(isPinned, root.GetProperty("isPinned").GetBoolean());
        provExp.Verify();
    }

    [TestMethod]
    public async Task PinEmail_NeedsEmailRead()
    {
        var (registry, factory) = Wire(new IProviderServiceCreateExpectations(),
            permissions: AccountPermissions.None.With(AccountPermission.EmailSend, true));

        var ex = await Assert.ThrowsExactlyAsync<McpException>(() => PinTool(registry, factory).PinEmail("acc-1", "e1", true));

        StringAssert.Contains(ex.Message, "does not permit reading email");
    }

    [TestMethod]
    [DataRow("google")]
    [DataRow("imap")]
    [DataRow("exchange")]
    public async Task NamedAccountWithoutPins_IsRefusedByName(string provider)
    {
        var (registry, factory) = Wire(new IProviderServiceCreateExpectations(), provider);
        Func<Task>[] calls =
        [
            () => PinTool(registry, factory).PinEmail("acc-1", "e1", true),
            () => new GetEmailsTool(registry, factory, NullLogger<GetEmailsTool>.Instance).GetEmails("acc-1", pinnedOnly: true),
            () => new SearchEmailsTool(registry, factory, NullLogger<SearchEmailsTool>.Instance).SearchEmails("x", "acc-1", pinnedOnly: true)
        ];

        foreach (var call in calls)
        {
            var ex = await Assert.ThrowsExactlyAsync<McpException>(call);
            Assert.AreEqual($"Account 'acc-1' does not support pinned emails. {EmailPins.UnsupportedMessage}", ex.Message);
        }
    }

    [TestMethod]
    public async Task PinnedOnly_AllAccounts_AsksOnlyThoseWithPins()
    {
        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.GetEmailsAsync("acc-1", Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), false, true, Arg.Any<CancellationToken>())
            .ReturnValue(Task.FromResult<IEnumerable<EmailMessage>>([Pinned]));
        provExp.Setups.SearchEmailsAsync("acc-1", "x", Arg.Any<int>(), Arg.Any<DateTime?>(), Arg.Any<DateTime?>(),
                Arg.Any<string?>(), false, true, Arg.Any<CancellationToken>())
            .ReturnValue(Task.FromResult<IEnumerable<EmailMessage>>([Pinned]));
        // Only the Microsoft provider may be resolved; a "google" lookup fails the test.
        var factExp = new IProviderServiceFactoryCreateExpectations();
        factExp.Setups.GetProvider("microsoft365").ReturnValue(provExp.Instance()).ExpectedCallCount(2);
        var factory = factExp.Instance();
        AccountInfo[] accounts = [TestData.CreateAccount(id: "acc-1"), TestData.CreateAccount(id: "acc-2", provider: "google")];

        var listed = await new GetEmailsTool(Enabled(accounts), factory, NullLogger<GetEmailsTool>.Instance)
            .GetEmails(pinnedOnly: true);
        var found = await new SearchEmailsTool(Enabled(accounts), factory, NullLogger<SearchEmailsTool>.Instance)
            .SearchEmails("x", pinnedOnly: true);

        foreach (var result in new[] { listed, found })
        {
            var root = JsonDocument.Parse(result).RootElement;
            Assert.IsTrue(root.GetProperty("emails").EnumerateArray().Single().GetProperty("isPinned").GetBoolean());
            Assert.AreEqual(JsonValueKind.Null, root.GetProperty("warnings").ValueKind);
        }
        provExp.Verify();
    }

    [TestMethod]
    public async Task PinnedOnly_NoAccountWithPins_SaysSo()
    {
        var tool = new GetEmailsTool(Enabled(TestData.CreateAccount(id: "acc-2", provider: "google")),
            new IProviderServiceFactoryCreateExpectations().Instance(), NullLogger<GetEmailsTool>.Instance);

        var ex = await Assert.ThrowsExactlyAsync<McpException>(() => tool.GetEmails(pinnedOnly: true));

        StringAssert.StartsWith(ex.Message, "No account supports pinned emails.");
    }

    [TestMethod]
    public async Task GetEmailDetails_ReportsIsPinned()
    {
        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.GetEmailDetailsAsync("acc-1", "e1", Arg.Any<CancellationToken>())
            .ReturnValue(Task.FromResult<EmailMessage?>(Pinned));
        var (registry, factory) = Wire(provExp);

        var result = await new GetEmailDetailsTool(registry, factory, NullLogger<GetEmailDetailsTool>.Instance)
            .GetEmailDetails("acc-1", "e1");

        Assert.IsTrue(JsonDocument.Parse(result).RootElement.GetProperty("isPinned").GetBoolean());
    }

    [TestMethod]
    [DataRow("microsoft365", true)]
    [DataRow("M365", true)]
    [DataRow("outlook.com", true)]
    [DataRow("hotmail", true)]
    [DataRow("google", false)]
    [DataRow("imap", false)]
    [DataRow("exchange", false)]
    [DataRow("ics", false)]
    public async Task ListAccounts_ReportsEmailPins(string provider, bool expected)
    {
        var result = await new ListAccountsTool(Enabled(TestData.CreateAccount(provider: provider)),
            NullLogger<ListAccountsTool>.Instance).ListAccounts();

        Assert.AreEqual(expected,
            JsonDocument.Parse(result).RootElement.GetProperty("accounts")[0].GetProperty("emailPins").GetBoolean());
        Assert.IsFalse(AccountCapabilities.HasEmailPins(
            TestData.CreateAccount(provider: provider, permissions: AccountPermissions.None)));
    }
}
