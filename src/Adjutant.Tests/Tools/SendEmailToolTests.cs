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
public class SendEmailToolTests
{
    [TestMethod]
    public async Task SendEmail_SpecificAccount_Success()
    {
        var account = TestData.CreateAccount(id: "acc-1", provider: "microsoft365");

        var regExp = new IAccountRegistryCreateExpectations();
        regExp.Setups.GetAccountAsync("acc-1")
            .ReturnValue(Task.FromResult<AccountInfo?>(account));

        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.SendEmailAsync(
            "acc-1", "to@example.com", "Subject", "Body", Arg.Any<string>(),
            Arg.Any<List<string>?>(), Arg.Any<IReadOnlyList<OutboundEmailAttachment>?>(),
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<List<string>?>(), Arg.Any<CancellationToken>())
            .ReturnValue(Task.FromResult("msg-123"));

        var factExp = new IProviderServiceFactoryCreateExpectations();
        factExp.Setups.GetProvider("microsoft365").ReturnValue(provExp.Instance());

        var tool = new SendEmailTool(regExp.Instance(), factExp.Instance(),
            new TestAttachmentStore(), NullLogger<SendEmailTool>.Instance);

        var result = await tool.SendEmail(new List<string> { "to@example.com" }, "Subject", "Body", "acc-1");
        var doc = JsonDocument.Parse(result);

        Assert.IsTrue(doc.RootElement.GetProperty("success").GetBoolean());
        Assert.AreEqual("msg-123", doc.RootElement.GetProperty("messageId").GetString());

        regExp.Verify();
        factExp.Verify();
        provExp.Verify();
    }

    [TestMethod]
    public async Task SendEmail_AccountNotFound_ThrowsMcpException()
    {
        var regExp = new IAccountRegistryCreateExpectations();
        regExp.Setups.GetAccountAsync("nonexistent")
            .ReturnValue(Task.FromResult<AccountInfo?>(null));

        var factExp = new IProviderServiceFactoryCreateExpectations();
        var tool = new SendEmailTool(regExp.Instance(), factExp.Instance(),
            new TestAttachmentStore(), NullLogger<SendEmailTool>.Instance);

        var ex = await Assert.ThrowsExactlyAsync<McpException>(
            () => tool.SendEmail(new List<string> { "to@example.com" }, "Subject", "Body", "nonexistent"));
        Assert.AreEqual("Account 'nonexistent' not found", ex.Message);
        regExp.Verify();
    }

    [TestMethod]
    public async Task SendEmail_NoAccountNoMatch_ThrowsMcpException()
    {
        var regExp = new IAccountRegistryCreateExpectations();
        regExp.Setups.GetAccountsByDomain("unknown.com")
            .ReturnValue([]);
        regExp.Setups.GetEnabledAccounts().ReturnValue([]);

        var factExp = new IProviderServiceFactoryCreateExpectations();
        var tool = new SendEmailTool(regExp.Instance(), factExp.Instance(),
            new TestAttachmentStore(), NullLogger<SendEmailTool>.Instance);

        var ex = await Assert.ThrowsExactlyAsync<McpException>(
            () => tool.SendEmail(new List<string> { "to@unknown.com" }, "Subject", "Body"));
        StringAssert.Contains(ex.Message, "No enabled account permits sending email");
        regExp.Verify();
    }

    [TestMethod]
    // Several accounts match the recipient's domain.
    [DataRow("to@shared.com", 1, 5, "second")]
    [DataRow("to@shared.com", 5, 5, "first")]
    // No account matches, so every account is a candidate.
    [DataRow("to@elsewhere.com", 1, 5, "second")]
    [DataRow("to@elsewhere.com", 0, 0, "first")]
    public async Task SendEmail_NoAccountGiven_UsesHighestPriority(
        string to, int firstPriority, int secondPriority, string expectedAccount)
    {
        AccountInfo[] accounts =
        [
            TestData.CreateAccount(id: "first", domains: ["shared.com"], priority: firstPriority),
            TestData.CreateAccount(id: "second", domains: ["shared.com"], priority: secondPriority)
        ];
        var regExp = new IAccountRegistryCreateExpectations();
        regExp.Setups.GetAccountsByDomain(Arg.Any<string>())
            .Callback(domain => accounts.Where(a => a.Domains.Contains(domain)));
        if (to.EndsWith("elsewhere.com"))
            regExp.Setups.GetEnabledAccounts().ReturnValue(accounts);

        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.SendEmailAsync(
            expectedAccount, to, "Subject", "Body", Arg.Any<string>(),
            Arg.Any<List<string>?>(), Arg.Any<IReadOnlyList<OutboundEmailAttachment>?>(),
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<List<string>?>(), Arg.Any<CancellationToken>())
            .ReturnValue(Task.FromResult("msg-123"));

        var factExp = new IProviderServiceFactoryCreateExpectations();
        factExp.Setups.GetProvider("microsoft365").ReturnValue(provExp.Instance());

        var tool = new SendEmailTool(regExp.Instance(), factExp.Instance(),
            new TestAttachmentStore(), NullLogger<SendEmailTool>.Instance);

        var doc = JsonDocument.Parse(await tool.SendEmail([to], "Subject", "Body"));

        Assert.AreEqual(expectedAccount, doc.RootElement.GetProperty("accountUsed").GetString());
        regExp.Verify();
        provExp.Verify();
    }

    [TestMethod]
    public async Task SendEmail_EmptyToList_ThrowsMcpException()
    {
        var regExp = new IAccountRegistryCreateExpectations();
        var factExp = new IProviderServiceFactoryCreateExpectations();
        var tool = new SendEmailTool(regExp.Instance(), factExp.Instance(),
            new TestAttachmentStore(), NullLogger<SendEmailTool>.Instance);

        var ex = await Assert.ThrowsExactlyAsync<McpException>(
            () => tool.SendEmail([], "Subject", "Body", "acc-1"));
        Assert.IsTrue(ex.Message.Contains("recipient", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task SendEmail_WithAttachment_PassesThroughToProvider()
    {
        var account = TestData.CreateAccount(id: "acc-1", provider: "microsoft365");

        var regExp = new IAccountRegistryCreateExpectations();
        regExp.Setups.GetAccountAsync("acc-1")
            .ReturnValue(Task.FromResult<AccountInfo?>(account));

        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.SendEmailAsync(
            "acc-1", "to@example.com", "Subject", "Body", Arg.Any<string>(),
            Arg.Any<List<string>?>(), Arg.Any<IReadOnlyList<OutboundEmailAttachment>?>(),
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<List<string>?>(), Arg.Any<CancellationToken>())
            .ReturnValue(Task.FromResult("msg-123"));

        var factExp = new IProviderServiceFactoryCreateExpectations();
        factExp.Setups.GetProvider("microsoft365").ReturnValue(provExp.Instance());

        var tool = new SendEmailTool(regExp.Instance(), factExp.Instance(),
            new TestAttachmentStore(), NullLogger<SendEmailTool>.Instance);

        var attachment = new OutboundEmailAttachment
        {
            Name = "hello.txt",
            ContentType = "text/plain",
            Base64Content = Convert.ToBase64String("hello"u8.ToArray()),
        };

        var result = await tool.SendEmail(
            new List<string> { "to@example.com" }, "Subject", "Body", "acc-1",
            attachments: new List<OutboundEmailAttachment> { attachment });

        var doc = JsonDocument.Parse(result);
        Assert.IsTrue(doc.RootElement.GetProperty("success").GetBoolean());

        regExp.Verify();
        factExp.Verify();
        provExp.Verify();
    }

    [TestMethod]
    public async Task SendEmail_PassesBccThroughToProvider()
    {
        var account = TestData.CreateAccount(id: "acc-1", provider: "microsoft365");

        var regExp = new IAccountRegistryCreateExpectations();
        regExp.Setups.GetAccountAsync("acc-1")
            .ReturnValue(Task.FromResult<AccountInfo?>(account));

        List<string>? capturedBcc = null;
        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.SendEmailAsync(
            "acc-1", "to@example.com", "Subject", "Body", Arg.Any<string>(),
            Arg.Any<List<string>?>(), Arg.Any<IReadOnlyList<OutboundEmailAttachment>?>(),
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<List<string>?>(), Arg.Any<CancellationToken>())
            .Callback((string _, string _, string _, string _, string _, List<string>? _,
                       IReadOnlyList<OutboundEmailAttachment>? _, string? _, string? _, List<string>? bcc, CancellationToken _) =>
            {
                capturedBcc = bcc;
                return Task.FromResult("msg-123");
            });

        var factExp = new IProviderServiceFactoryCreateExpectations();
        factExp.Setups.GetProvider("microsoft365").ReturnValue(provExp.Instance());

        var tool = new SendEmailTool(regExp.Instance(), factExp.Instance(),
            new TestAttachmentStore(), NullLogger<SendEmailTool>.Instance);

        await tool.SendEmail(new List<string> { "to@example.com" }, "Subject", "Body", "acc-1",
            bcc: new List<string> { "hidden@example.com" });

        CollectionAssert.AreEqual(new[] { "hidden@example.com" }, capturedBcc);
        provExp.Verify();
    }

    [TestMethod]
    public async Task SendEmail_AttachmentMissingName_ThrowsMcpException()
    {
        var regExp = new IAccountRegistryCreateExpectations();
        var factExp = new IProviderServiceFactoryCreateExpectations();
        var tool = new SendEmailTool(regExp.Instance(), factExp.Instance(),
            new TestAttachmentStore(), NullLogger<SendEmailTool>.Instance);

        var ex = await Assert.ThrowsExactlyAsync<McpException>(
            () => tool.SendEmail(
                new List<string> { "to@example.com" }, "Subject", "Body", "acc-1",
                attachments: new List<OutboundEmailAttachment>
                {
                    new() { Name = "", Base64Content = "aGVsbG8=" },
                }));
        Assert.IsTrue(ex.Message.Contains("name is required", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task SendEmail_AttachmentMissingContent_ThrowsMcpException()
    {
        var regExp = new IAccountRegistryCreateExpectations();
        var factExp = new IProviderServiceFactoryCreateExpectations();
        var tool = new SendEmailTool(regExp.Instance(), factExp.Instance(),
            new TestAttachmentStore(), NullLogger<SendEmailTool>.Instance);

        var ex = await Assert.ThrowsExactlyAsync<McpException>(
            () => tool.SendEmail(
                new List<string> { "to@example.com" }, "Subject", "Body", "acc-1",
                attachments: new List<OutboundEmailAttachment>
                {
                    new() { Name = "x.txt", Base64Content = "" },
                }));
        Assert.IsTrue(ex.Message.Contains("base64Content", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task SendEmail_AttachmentExceedsTotalCap_ThrowsMcpException()
    {
        var regExp = new IAccountRegistryCreateExpectations();
        var factExp = new IProviderServiceFactoryCreateExpectations();
        var tool = new SendEmailTool(regExp.Instance(), factExp.Instance(),
            new TestAttachmentStore(), NullLogger<SendEmailTool>.Instance);

        // 35 MB of base64 chars decodes to ~26 MB, just over the 25 MB cap.
        var bigBase64 = new string('A', 35 * 1024 * 1024);
        var ex = await Assert.ThrowsExactlyAsync<McpException>(
            () => tool.SendEmail(
                new List<string> { "to@example.com" }, "Subject", "Body", "acc-1",
                attachments: new List<OutboundEmailAttachment>
                {
                    new() { Name = "a.bin", Base64Content = bigBase64 },
                }));
        Assert.IsTrue(ex.Message.Contains("exceeds", StringComparison.OrdinalIgnoreCase));
    }
}
