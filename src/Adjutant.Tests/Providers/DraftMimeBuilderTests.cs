using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using MailKit;
using Microsoft.Graph.Models;
using MimeKit;

namespace Adjutant.Tests.Providers;

/// <summary>
/// The MIME that Gmail and IMAP drafts are built from: threading headers and subjects on
/// replies and forwards, recipients, the quote, and edits to a stored draft. Also the provider
/// helpers that do not need a live server.
/// </summary>
[TestClass]
public class DraftMimeBuilderTests
{
    private const string Self = "me@example.com";

    private static MimeMessage Original()
    {
        var m = new MimeMessage();
        m.From.Add(MailboxAddress.Parse("alice@example.com"));
        m.To.Add(MailboxAddress.Parse(Self));
        m.To.Add(MailboxAddress.Parse("bob@example.com"));
        m.Cc.Add(MailboxAddress.Parse("carol@example.com"));
        m.Subject = "Quarterly plan";
        m.MessageId = "orig-123@example.com";
        m.References.Add("root-1@example.com");
        m.Date = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

        var builder = new BodyBuilder { HtmlBody = "<html><body><p>Original text</p></body></html>" };
        builder.Attachments.Add("plan.pdf", [1, 2, 3], new MimeKit.ContentType("application", "pdf"));
        m.Body = builder.ToMessageBody();
        return m;
    }

    private static List<string> Addresses(InternetAddressList list) =>
        list.Mailboxes.Select(a => a.Address).ToList();

    [TestMethod]
    public void Reply_CarriesThreadingHeadersAndReSubject()
    {
        var reply = DraftMimeBuilder.CreateResponse(Original(), DraftResponseKind.Reply,
            new DraftContent { Body = "<p>Thanks</p>", BodyFormat = "html" }, Self, true, null);

        Assert.AreEqual("orig-123@example.com", reply.InReplyTo);
        CollectionAssert.AreEqual(new[] { "root-1@example.com", "orig-123@example.com" }, reply.References.ToList());
        Assert.AreEqual("Re: Quarterly plan", reply.Subject);
        CollectionAssert.AreEqual(new[] { "alice@example.com" }, Addresses(reply.To));
        Assert.AreEqual(0, reply.Cc.Count);
        Assert.AreEqual(0, reply.Attachments.Count(), "replies never carry the original's attachments");
        Assert.IsFalse(string.IsNullOrEmpty(reply.MessageId));
    }

    [TestMethod]
    public void Reply_PutsTheNewBodyAboveTheQuote()
    {
        var reply = DraftMimeBuilder.CreateResponse(Original(), DraftResponseKind.Reply,
            new DraftContent { Body = "<p>Thanks</p>", BodyFormat = "html" }, Self, true, null);

        var html = reply.HtmlBody!;
        var newAt = html.IndexOf("Thanks", StringComparison.Ordinal);
        var quoteAt = html.IndexOf("Original text", StringComparison.Ordinal);
        Assert.IsTrue(newAt >= 0 && quoteAt > newAt, html);
        StringAssert.Contains(html, "<blockquote");
        StringAssert.Contains(html, "wrote:");
    }

    [TestMethod]
    public void TextReply_QuotesTheOriginalLineByLine()
    {
        var reply = DraftMimeBuilder.CreateResponse(Original(), DraftResponseKind.Reply,
            new DraftContent { Body = "Thanks", BodyFormat = "text" }, Self, true, null);

        StringAssert.StartsWith(reply.TextBody, "Thanks");
        StringAssert.Contains(reply.TextBody, "> Original text");
    }

    [TestMethod]
    public void ReplyAll_IncludesEveryoneButSelf_AndAddsExtraRecipients()
    {
        var reply = DraftMimeBuilder.CreateResponse(Original(), DraftResponseKind.ReplyAll,
            new DraftContent
            {
                Body = "Thanks",
                BodyFormat = "html",
                To = ["dave@example.com"],
                Bcc = ["boss@example.com"]
            }, Self, true, null);

        CollectionAssert.AreEquivalent(
            new[] { "alice@example.com", "bob@example.com", "dave@example.com" }, Addresses(reply.To));
        CollectionAssert.AreEqual(new[] { "carol@example.com" }, Addresses(reply.Cc));
        CollectionAssert.AreEqual(new[] { "boss@example.com" }, Addresses(reply.Bcc));
    }

    [TestMethod]
    public void Reply_UsesReplyToWhenPresent()
    {
        var original = Original();
        original.ReplyTo.Add(MailboxAddress.Parse("list@example.com"));

        var reply = DraftMimeBuilder.CreateResponse(original, DraftResponseKind.Reply,
            new DraftContent { Body = "x" }, Self, true, null);

        CollectionAssert.AreEqual(new[] { "list@example.com" }, Addresses(reply.To));
    }

    [TestMethod]
    public void Forward_HasFwSubject_ThreadingHeaders_AndKeepsAttachments()
    {
        var forward = DraftMimeBuilder.CreateResponse(Original(), DraftResponseKind.Forward,
            new DraftContent { Body = "FYI", BodyFormat = "html", To = ["erin@example.com"] }, Self, true, null);

        Assert.AreEqual("Fw: Quarterly plan", forward.Subject);
        Assert.AreEqual("orig-123@example.com", forward.InReplyTo);
        CollectionAssert.AreEqual(new[] { "erin@example.com" }, Addresses(forward.To));
        Assert.AreEqual(0, forward.Cc.Count);
        Assert.AreEqual("plan.pdf", forward.Attachments.OfType<MimePart>().Single().FileName);
        StringAssert.Contains(forward.HtmlBody, "Forwarded message");
    }

    [TestMethod]
    public void Forward_CanDropTheOriginalsAttachments()
    {
        var forward = DraftMimeBuilder.CreateResponse(Original(), DraftResponseKind.Forward,
            new DraftContent { Body = "FYI", To = ["erin@example.com"] }, Self, includeOriginalAttachments: false, null);

        Assert.AreEqual(0, forward.Attachments.Count());
    }

    [TestMethod]
    [DataRow("Re: Hello", DraftResponseKind.Reply, "Re: Hello")]
    [DataRow("RE: Hello", DraftResponseKind.ReplyAll, "RE: Hello")]
    [DataRow("Hello", DraftResponseKind.Reply, "Re: Hello")]
    [DataRow("Fwd: Hello", DraftResponseKind.Forward, "Fwd: Hello")]
    [DataRow("Re: Hello", DraftResponseKind.Forward, "Fw: Re: Hello")]
    public void ResponseSubject_DoesNotStackPrefixes(string subject, DraftResponseKind kind, string expected) =>
        Assert.AreEqual(expected, DraftMimeBuilder.ResponseSubject(subject, kind));

    [TestMethod]
    public void CreateNew_SetsRecipientsIncludingBcc()
    {
        var draft = DraftMimeBuilder.CreateNew(new DraftContent
        {
            To = ["a@example.com"],
            Cc = ["b@example.com"],
            Bcc = ["c@example.com"],
            Subject = "Hi",
            Body = "<p>Hello</p>",
            BodyFormat = "html",
            Attachments = [new OutboundEmailAttachment { Name = "x.txt", Base64Content = Convert.ToBase64String([65]) }]
        }, MailboxAddress.Parse(Self));

        CollectionAssert.AreEqual(new[] { "c@example.com" }, Addresses(draft.Bcc));
        Assert.AreEqual(Self, draft.From.Mailboxes.Single().Address);
        Assert.AreEqual("<p>Hello</p>", draft.HtmlBody);
        Assert.AreEqual("x.txt", draft.Attachments.OfType<MimePart>().Single().FileName);
    }

    [TestMethod]
    public void ApplyChanges_ReplacesOnlyWhatIsGiven_AndKeepsAttachments()
    {
        var draft = DraftMimeBuilder.CreateResponse(Original(), DraftResponseKind.Forward,
            new DraftContent { Body = "FYI", To = ["erin@example.com"] }, Self, true, null);

        DraftMimeBuilder.ApplyChanges(draft, new DraftContent { Subject = "Changed", Cc = ["frank@example.com"] });

        Assert.AreEqual("Changed", draft.Subject);
        CollectionAssert.AreEqual(new[] { "erin@example.com" }, Addresses(draft.To));
        CollectionAssert.AreEqual(new[] { "frank@example.com" }, Addresses(draft.Cc));
        Assert.AreEqual("orig-123@example.com", draft.InReplyTo, "threading survives an edit");
        StringAssert.Contains(draft.HtmlBody, "FYI");

        DraftMimeBuilder.ApplyChanges(draft, new DraftContent { Body = "New text", BodyFormat = "text" });

        Assert.AreEqual("New text", draft.TextBody);
        Assert.IsNull(draft.HtmlBody);
        Assert.AreEqual(1, draft.Attachments.Count(), "attachments not replaced are kept");

        DraftMimeBuilder.ApplyChanges(draft, new DraftContent { Attachments = [] });

        Assert.AreEqual(0, draft.Attachments.Count());
        Assert.AreEqual("New text", draft.TextBody, "replacing attachments keeps the body");
    }

    [TestMethod]
    public void HasRecipients_CountsBcc()
    {
        var m = new MimeMessage();
        Assert.IsFalse(DraftMimeBuilder.HasRecipients(m));
        m.Bcc.Add(MailboxAddress.Parse("a@example.com"));
        Assert.IsTrue(DraftMimeBuilder.HasRecipients(m));
    }

    // ── Provider helpers ─────────────────────────────────────────────

    [TestMethod]
    public void ImapDraftAppend_IsFlaggedDraftAndSeen_WithTheMarkerKeyword()
    {
        var request = ImapProviderService.BuildDraftAppend(new MimeMessage(),
            [ImapProviderService.MarkerKeyword("Adjutant")!]);

        Assert.IsTrue(request.Flags.HasFlag(MessageFlags.Draft));
        Assert.IsTrue(request.Flags.HasFlag(MessageFlags.Seen));
        CollectionAssert.AreEqual(new[] { "$Adjutant" }, request.Keywords!.ToList());
    }

    [TestMethod]
    public void ImapDraftAppend_WithoutMarker_HasNoKeywords()
    {
        var request = ImapProviderService.BuildDraftAppend(new MimeMessage(), null);

        Assert.IsTrue(request.Flags.HasFlag(MessageFlags.Draft));
        Assert.IsTrue(request.Keywords is null || request.Keywords.Count == 0);
    }

    [TestMethod]
    [DataRow("Adjutant", "$Adjutant")]
    [DataRow("My Agent", "$MyAgent")]
    [DataRow("$Custom", "$Custom")]
    [DataRow("", null)]
    [DataRow(null, null)]
    public void ImapMarkerKeyword_IsAValidAtom(string? marker, string? expected) =>
        Assert.AreEqual(expected, ImapProviderService.MarkerKeyword(marker));

    [TestMethod]
    public void GmailRaw_RoundTripsAReplyWithItsThreadingHeaders()
    {
        var reply = DraftMimeBuilder.CreateResponse(Original(), DraftResponseKind.Reply,
            new DraftContent { Body = "Thanks" }, Self, true, null);

        var raw = GoogleProviderService.EncodeRaw(reply);
        Assert.IsFalse(raw.Contains('+') || raw.Contains('/') || raw.Contains('='), "base64url without padding");

        var decoded = GoogleProviderService.DecodeRaw(raw);
        Assert.AreEqual("orig-123@example.com", decoded.InReplyTo);
        Assert.AreEqual("Re: Quarterly plan", decoded.Subject);
    }

    [TestMethod]
    public void GmailDraftLink_OpensTheDraftsCompose() =>
        Assert.AreEqual("https://mail.google.com/mail/u/0/#drafts?compose=18c2f",
            GoogleProviderService.DraftWebLink("18c2f"));

    [TestMethod]
    public void GraphResponse_PutsNewHtmlInsideTheQuotedBody()
    {
        var quoted = new ItemBody
        {
            ContentType = BodyType.Html,
            Content = "<html><head></head><body><div id=\"divRplyFwdMsg\">From: Alice</div></body></html>"
        };

        var result = GraphMailDrafts.PrependToQuotedBody(quoted, "<p>Thanks</p>", newBodyIsHtml: true);

        StringAssert.StartsWith(result, "<html><head></head><body><div><p>Thanks</p></div><div id=\"divRplyFwdMsg\">");
    }

    [TestMethod]
    public void GraphResponse_TextQuote_GetsTextOnTop()
    {
        var quoted = new ItemBody { ContentType = BodyType.Text, Content = "From: Alice" };

        var result = GraphMailDrafts.PrependToQuotedBody(quoted, "<p>Thanks</p>", newBodyIsHtml: true);

        Assert.AreEqual("Thanks\r\n\r\nFrom: Alice", result);
    }

    [TestMethod]
    public void EwsOwaLink_UsesTheEwsHost() =>
        Assert.AreEqual("https://mail.example.com/owa/?ItemID=AAMk%2Babc%3D&exvsurl=1&viewmodel=ReadMessageItem",
            ExchangeEwsProviderService.OwaLink("https://mail.example.com/EWS/Exchange.asmx", "AAMk+abc="));
}
