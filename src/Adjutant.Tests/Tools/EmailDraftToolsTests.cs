using System.Text.Json;
using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Adjutant.Core.Tools;
using Adjutant.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using Rocks;

namespace Adjutant.Tests.Tools;

/// <summary>
/// The draft tools: drafting is its own permission (allowed while sending is denied),
/// send_draft is gated like send_email, arguments are checked before any account is touched, and
/// a refused call never consumes single-use attachment stash ids.
/// </summary>
[TestClass]
public class EmailDraftToolsTests
{
    private static readonly DraftWriteResult Written = new()
    {
        DraftId = "draft-1",
        EmailId = "msg-1",
        WebLink = "https://outlook.office.com/mail/drafts/id/msg-1",
        Threaded = true
    };

    private static EmailDraftTools CreateTool(
        IAccountRegistry registry,
        IProviderServiceFactory factory,
        TestAttachmentStore? store = null,
        string? markerName = DraftsConfiguration.DefaultMarkerName) =>
        new(registry, factory, store ?? new TestAttachmentStore(),
            new TestOptionsMonitor<AdjutantConfiguration>(new AdjutantConfiguration
            {
                Drafts = new DraftsConfiguration { MarkerName = markerName }
            }),
            NullLogger<EmailDraftTools>.Instance);

    private static IAccountRegistryCreateExpectations Registry(AccountInfo account)
    {
        var regExp = new IAccountRegistryCreateExpectations();
        regExp.Setups.GetAccountAsync(account.Id).ReturnValue(Task.FromResult<AccountInfo?>(account));
        return regExp;
    }

    private static IProviderServiceFactoryCreateExpectations Factory(IProviderServiceCreateExpectations provExp)
    {
        var factExp = new IProviderServiceFactoryCreateExpectations();
        factExp.Setups.GetProvider("microsoft365").ReturnValue(provExp.Instance());
        return factExp;
    }

    // ── create_draft ─────────────────────────────────────────────────

    [TestMethod]
    public async Task CreateDraft_AllowedWhenSendingIsDenied()
    {
        var account = TestData.CreateAccount(id: "acc-1",
            permissions: AccountPermissions.All.With(AccountPermission.EmailSend, false));
        DraftContent? captured = null;
        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.CreateDraftAsync("acc-1", Arg.Any<DraftContent>(), Arg.Any<CancellationToken>())
            .Callback((string _, DraftContent draft, CancellationToken _) =>
            {
                captured = draft;
                return Task.FromResult(Written);
            });
        var regExp = Registry(account);
        var factExp = Factory(provExp);

        var result = await CreateTool(regExp.Instance(), factExp.Instance()).CreateDraft(
            "acc-1", ["to@example.com"], "Subject", "<p>Hi</p>",
            cc: ["cc@example.com"], bcc: ["hidden@example.com"]);

        var root = JsonDocument.Parse(result).RootElement;
        Assert.IsTrue(root.GetProperty("success").GetBoolean());
        Assert.AreEqual("acc-1", root.GetProperty("accountId").GetString());
        Assert.AreEqual("draft-1", root.GetProperty("draftId").GetString());
        Assert.AreEqual("msg-1", root.GetProperty("emailId").GetString());
        Assert.AreEqual(Written.WebLink, root.GetProperty("webLink").GetString());
        Assert.IsTrue(root.GetProperty("threaded").GetBoolean());

        Assert.IsNotNull(captured);
        CollectionAssert.AreEqual(new[] { "to@example.com" }, captured!.To);
        CollectionAssert.AreEqual(new[] { "cc@example.com" }, captured.Cc);
        CollectionAssert.AreEqual(new[] { "hidden@example.com" }, captured.Bcc);
        Assert.AreEqual("Subject", captured.Subject);
        Assert.AreEqual("Adjutant", captured.Marker);

        regExp.Verify();
        factExp.Verify();
        provExp.Verify();
    }

    [TestMethod]
    public async Task CreateDraft_EmptyMarkerName_TurnsTheMarkerOff()
    {
        var account = TestData.CreateAccount(id: "acc-1");
        DraftContent? captured = null;
        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.CreateDraftAsync("acc-1", Arg.Any<DraftContent>(), Arg.Any<CancellationToken>())
            .Callback((string _, DraftContent draft, CancellationToken _) =>
            {
                captured = draft;
                return Task.FromResult(Written);
            });

        await CreateTool(Registry(account).Instance(), Factory(provExp).Instance(), markerName: "")
            .CreateDraft("acc-1", ["to@example.com"], "Subject", "Body");

        Assert.IsNull(captured!.Marker);
    }

    [TestMethod]
    public async Task CreateDraft_WithoutEmailDraft_IsRefused_AndLeavesStashIdsUnconsumed()
    {
        var account = TestData.CreateAccount(id: "acc-1",
            permissions: AccountPermissions.All.With(AccountPermission.EmailDraft, false));
        var store = new TestAttachmentStore();
        store.Seed("stash-1", "report.pdf", [1, 2, 3]);
        var regExp = Registry(account);

        var tool = CreateTool(regExp.Instance(), new IProviderServiceFactoryCreateExpectations().Instance(), store);
        var ex = await Assert.ThrowsExactlyAsync<McpException>(() => tool.CreateDraft(
            "acc-1", ["to@example.com"], "Subject", "Body",
            attachments: [new OutboundEmailAttachment { AttachmentId = "stash-1" }]));

        StringAssert.Contains(ex.Message, "does not permit drafting email");
        StringAssert.Contains(ex.Message, "emailSend", "the message names what is permitted");
        Assert.AreEqual(0, store.ConsumedIds.Count, "a refused draft must not consume stash ids");
        Assert.IsNotNull(store.TryRead("stash-1"));
        regExp.Verify();
    }

    [TestMethod]
    public async Task CreateDraft_OnReadOnlyJsonAccount_IsRefused()
    {
        var account = TestData.CreateAccount(id: "json-1", provider: "json",
            providerConfig: new() { ["emailsFilePath"] = "/data/emails.json" });
        var regExp = Registry(account);

        var tool = CreateTool(regExp.Instance(), new IProviderServiceFactoryCreateExpectations().Instance());
        var ex = await Assert.ThrowsExactlyAsync<McpException>(
            () => tool.CreateDraft("json-1", ["to@example.com"], "Subject", "Body"));

        StringAssert.Contains(ex.Message, "does not permit drafting email");
        regExp.Verify();
    }

    [TestMethod]
    public async Task CreateDraft_ResolvesStashIds_WhenAllowed()
    {
        var account = TestData.CreateAccount(id: "acc-1");
        var store = new TestAttachmentStore();
        store.Seed("stash-1", "report.pdf", [1, 2, 3], "application/pdf");
        DraftContent? captured = null;
        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.CreateDraftAsync("acc-1", Arg.Any<DraftContent>(), Arg.Any<CancellationToken>())
            .Callback((string _, DraftContent draft, CancellationToken _) =>
            {
                captured = draft;
                return Task.FromResult(Written);
            });

        await CreateTool(Registry(account).Instance(), Factory(provExp).Instance(), store).CreateDraft(
            "acc-1", ["to@example.com"], "Subject", "Body",
            attachments: [new OutboundEmailAttachment { AttachmentId = "stash-1" }]);

        CollectionAssert.AreEqual(new[] { "stash-1" }, store.ConsumedIds);
        Assert.AreEqual("report.pdf", captured!.Attachments![0].Name);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, captured.Attachments[0].DecodeBytes());
    }

    [TestMethod]
    [DataRow("", "Subject", "html", "accountId is required")]
    [DataRow("acc-1", "Subject", "markdown", "bodyFormat must be")]
    [DataRow("acc-1", "Subject", "multipart", "textBody' and 'htmlBody' are required")]
    public async Task CreateDraft_BadArguments_AreRefusedBeforeAnyAccountLookup(
        string accountId, string subject, string bodyFormat, string expected)
    {
        var regExp = new IAccountRegistryCreateExpectations();
        var tool = CreateTool(regExp.Instance(), new IProviderServiceFactoryCreateExpectations().Instance());

        var ex = await Assert.ThrowsExactlyAsync<McpException>(
            () => tool.CreateDraft(accountId, ["to@example.com"], subject, "Body", bodyFormat));

        StringAssert.Contains(ex.Message, expected);
        regExp.Verify();
    }

    [TestMethod]
    public async Task CreateDraft_NoRecipients_IsRefused()
    {
        var tool = CreateTool(new IAccountRegistryCreateExpectations().Instance(),
            new IProviderServiceFactoryCreateExpectations().Instance());

        var ex = await Assert.ThrowsExactlyAsync<McpException>(() => tool.CreateDraft("acc-1", [], "Subject", "Body"));

        StringAssert.Contains(ex.Message, "At least one recipient");
    }

    // ── create_response_draft ────────────────────────────────────────

    [TestMethod]
    public async Task CreateResponseDraft_ForwardWithoutTo_IsRefused()
    {
        var regExp = new IAccountRegistryCreateExpectations();
        var tool = CreateTool(regExp.Instance(), new IProviderServiceFactoryCreateExpectations().Instance());

        var ex = await Assert.ThrowsExactlyAsync<McpException>(
            () => tool.CreateResponseDraft("acc-1", "msg-9", "forward", "FYI"));

        StringAssert.Contains(ex.Message, "forward needs at least one recipient");
        regExp.Verify();
    }

    [TestMethod]
    public async Task CreateResponseDraft_UnknownKind_IsRefused()
    {
        var tool = CreateTool(new IAccountRegistryCreateExpectations().Instance(),
            new IProviderServiceFactoryCreateExpectations().Instance());

        var ex = await Assert.ThrowsExactlyAsync<McpException>(
            () => tool.CreateResponseDraft("acc-1", "msg-9", "respond", "Hi"));

        StringAssert.Contains(ex.Message, "kind must be");
    }

    [TestMethod]
    public async Task CreateResponseDraft_NeedsEmailRead()
    {
        var account = TestData.CreateAccount(id: "acc-1",
            permissions: AccountPermissions.None.With(AccountPermission.EmailDraft, true));
        var regExp = Registry(account);
        var tool = CreateTool(regExp.Instance(), new IProviderServiceFactoryCreateExpectations().Instance());

        var ex = await Assert.ThrowsExactlyAsync<McpException>(
            () => tool.CreateResponseDraft("acc-1", "msg-9", "reply", "Thanks"));

        StringAssert.Contains(ex.Message, "does not permit reading email");
    }

    [TestMethod]
    [DataRow("reply", DraftResponseKind.Reply)]
    [DataRow("replyAll", DraftResponseKind.ReplyAll)]
    [DataRow("reply_all", DraftResponseKind.ReplyAll)]
    [DataRow("Forward", DraftResponseKind.Forward)]
    public async Task CreateResponseDraft_PassesKindAndBody(string kind, DraftResponseKind expected)
    {
        var account = TestData.CreateAccount(id: "acc-1",
            permissions: AccountPermissions.All.With(AccountPermission.EmailSend, false));
        DraftResponseKind? capturedKind = null;
        DraftContent? captured = null;
        bool? capturedInclude = null;
        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.CreateResponseDraftAsync("acc-1", "msg-9", Arg.Any<DraftResponseKind>(),
                Arg.Any<DraftContent>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Callback((string _, string _, DraftResponseKind k, DraftContent draft, bool include, CancellationToken _) =>
            {
                capturedKind = k;
                captured = draft;
                capturedInclude = include;
                return Task.FromResult(Written);
            });

        await CreateTool(Registry(account).Instance(), Factory(provExp).Instance()).CreateResponseDraft(
            "acc-1", "msg-9", kind, "Sounds good", to: ["extra@example.com"], bcc: ["me@example.com"],
            includeOriginalAttachments: false);

        Assert.AreEqual(expected, capturedKind);
        Assert.AreEqual("Sounds good", captured!.Body);
        CollectionAssert.AreEqual(new[] { "me@example.com" }, captured.Bcc);
        Assert.IsFalse(capturedInclude);
        provExp.Verify();
    }

    // ── update_draft / delete_draft ──────────────────────────────────

    [TestMethod]
    public async Task UpdateDraft_NothingToChange_IsRefused()
    {
        var tool = CreateTool(new IAccountRegistryCreateExpectations().Instance(),
            new IProviderServiceFactoryCreateExpectations().Instance());

        var ex = await Assert.ThrowsExactlyAsync<McpException>(() => tool.UpdateDraft("acc-1", "draft-1"));

        StringAssert.Contains(ex.Message, "Nothing to change");
    }

    [TestMethod]
    public async Task UpdateDraft_PassesOnlyTheGivenFields()
    {
        var account = TestData.CreateAccount(id: "acc-1");
        DraftContent? captured = null;
        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.UpdateDraftAsync("acc-1", "draft-1", Arg.Any<DraftContent>(), Arg.Any<CancellationToken>())
            .Callback((string _, string _, DraftContent changes, CancellationToken _) =>
            {
                captured = changes;
                return Task.FromResult(Written);
            });

        await CreateTool(Registry(account).Instance(), Factory(provExp).Instance())
            .UpdateDraft("acc-1", "draft-1", cc: [], subject: "New subject");

        Assert.AreEqual("New subject", captured!.Subject);
        Assert.IsNotNull(captured.Cc, "an empty list is a deliberate 'remove all'");
        Assert.AreEqual(0, captured.Cc.Count);
        Assert.IsNull(captured.To);
        Assert.IsNull(captured.Body);
        Assert.IsNull(captured.BodyFormat);
        Assert.IsNull(captured.Attachments);
    }

    [TestMethod]
    public async Task UpdateDraft_OnANonDraft_IsRefusedWithTheReason()
    {
        var account = TestData.CreateAccount(id: "acc-1");
        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.UpdateDraftAsync("acc-1", "msg-1", Arg.Any<DraftContent>(), Arg.Any<CancellationToken>())
            .Callback((string _, string id, DraftContent _, CancellationToken _) =>
                Task.FromException<DraftWriteResult>(new NotADraftException(id)));

        var ex = await Assert.ThrowsExactlyAsync<McpException>(() =>
            CreateTool(Registry(account).Instance(), Factory(provExp).Instance())
                .UpdateDraft("acc-1", "msg-1", subject: "x"));

        StringAssert.Contains(ex.Message, "'msg-1' is not a draft");
    }

    [TestMethod]
    public async Task DeleteDraft_OnANonDraft_IsRefusedWithTheReason()
    {
        var account = TestData.CreateAccount(id: "acc-1");
        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.DeleteDraftAsync("acc-1", "msg-1", Arg.Any<CancellationToken>())
            .Callback((string _, string id, CancellationToken _) => Task.FromException(new NotADraftException(id)));

        var ex = await Assert.ThrowsExactlyAsync<McpException>(() =>
            CreateTool(Registry(account).Instance(), Factory(provExp).Instance()).DeleteDraft("acc-1", "msg-1"));

        StringAssert.Contains(ex.Message, "is not a draft");
    }

    [TestMethod]
    public async Task DeleteDraft_WithoutEmailDraft_IsRefused()
    {
        var account = TestData.CreateAccount(id: "acc-1",
            permissions: AccountPermissions.All.With(AccountPermission.EmailDraft, false));

        var ex = await Assert.ThrowsExactlyAsync<McpException>(() =>
            CreateTool(Registry(account).Instance(), new IProviderServiceFactoryCreateExpectations().Instance())
                .DeleteDraft("acc-1", "draft-1"));

        StringAssert.Contains(ex.Message, "does not permit drafting email");
    }

    // ── send_draft ───────────────────────────────────────────────────

    [TestMethod]
    public async Task SendDraft_WithoutEmailSend_IsRefused_EvenWhenDraftingIsAllowed()
    {
        var account = TestData.CreateAccount(id: "acc-1",
            permissions: AccountPermissions.All.With(AccountPermission.EmailSend, false));
        var regExp = Registry(account);

        var ex = await Assert.ThrowsExactlyAsync<McpException>(() =>
            CreateTool(regExp.Instance(), new IProviderServiceFactoryCreateExpectations().Instance())
                .SendDraft("acc-1", "draft-1"));

        StringAssert.Contains(ex.Message, "does not permit sending email");
        StringAssert.Contains(ex.Message, "emailDraft");
        regExp.Verify();
    }

    [TestMethod]
    public async Task SendDraft_SendsAndReportsLikeSendEmail()
    {
        var account = TestData.CreateAccount(id: "acc-1");
        string? capturedMarker = null;
        var provExp = new IProviderServiceCreateExpectations();
        provExp.Setups.SendDraftAsync("acc-1", "draft-1", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Callback((string _, string _, string? marker, CancellationToken _) =>
            {
                capturedMarker = marker;
                return Task.FromResult("sent-1");
            });

        var result = await CreateTool(Registry(account).Instance(), Factory(provExp).Instance())
            .SendDraft("acc-1", "draft-1");

        var root = JsonDocument.Parse(result).RootElement;
        Assert.IsTrue(root.GetProperty("success").GetBoolean());
        Assert.AreEqual("sent-1", root.GetProperty("messageId").GetString());
        Assert.AreEqual("acc-1", root.GetProperty("accountUsed").GetString());
        Assert.AreEqual("Adjutant", capturedMarker, "the marker is passed so the provider can strip it");
        provExp.Verify();
    }

    [TestMethod]
    public async Task SendDraft_OnReadOnlyJsonAccount_IsRefused()
    {
        var account = TestData.CreateAccount(id: "json-1", provider: "json",
            providerConfig: new() { ["emailsFilePath"] = "/data/emails.json" });

        var ex = await Assert.ThrowsExactlyAsync<McpException>(() =>
            CreateTool(Registry(account).Instance(), new IProviderServiceFactoryCreateExpectations().Instance())
                .SendDraft("json-1", "draft-1"));

        StringAssert.Contains(ex.Message, "does not permit sending email");
    }
}
