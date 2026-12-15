using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Adjutant.Core.Models;
using MimeKit;

namespace Adjutant.Core.Providers;

/// <summary>
/// Builds draft messages as MIME, for the providers that store drafts as raw messages (Gmail
/// and IMAP): new drafts, threaded replies and forwards of an original, and changes to a draft.
/// </summary>
internal static partial class DraftMimeBuilder
{
    /// <summary>Builds a new draft from <paramref name="draft"/>.</summary>
    public static MimeMessage CreateNew(DraftContent draft, MailboxAddress? from)
    {
        var message = new MimeMessage();
        if (from is not null)
            message.From.Add(from);
        AddAll(message.To, draft.To);
        AddAll(message.Cc, draft.Cc);
        AddAll(message.Bcc, draft.Bcc);
        message.Subject = draft.Subject ?? string.Empty;
        message.Body = BuildBody(draft, keepAttachments: null);
        EnsureMessageId(message);
        return message;
    }

    /// <summary>
    /// Builds a reply, reply-all or forward of <paramref name="original"/>: Re:/Fw: subject,
    /// In-Reply-To and References for threading, recipients taken from the original (minus
    /// <paramref name="selfAddress"/>) plus those in <paramref name="draft"/>, and the new body
    /// above a quote of the original.
    /// </summary>
    public static MimeMessage CreateResponse(
        MimeMessage original,
        DraftResponseKind kind,
        DraftContent draft,
        string? selfAddress,
        bool includeOriginalAttachments,
        MailboxAddress? from)
    {
        var message = new MimeMessage();
        if (from is not null)
            message.From.Add(from);

        message.Subject = ResponseSubject(original.Subject, kind);

        if (!string.IsNullOrEmpty(original.MessageId))
        {
            message.InReplyTo = original.MessageId;
            foreach (var id in original.References)
                message.References.Add(id);
            message.References.Add(original.MessageId);
        }

        var to = new List<MailboxAddress>();
        var cc = new List<MailboxAddress>();
        if (kind != DraftResponseKind.Forward)
        {
            var fromSelf = IsSelf(original.From.Mailboxes.FirstOrDefault(), selfAddress);
            var replyTargets = original.ReplyTo.Mailboxes.Any()
                ? original.ReplyTo.Mailboxes
                : fromSelf ? original.To.Mailboxes : original.From.Mailboxes;
            AddDistinct(to, replyTargets, selfAddress: null);

            if (kind == DraftResponseKind.ReplyAll)
            {
                AddDistinct(to, original.To.Mailboxes, selfAddress);
                AddDistinct(cc, original.Cc.Mailboxes, selfAddress, exclude: to);
            }
        }

        AddDistinct(to, Parse(draft.To), selfAddress: null);
        AddDistinct(cc, Parse(draft.Cc), selfAddress: null, exclude: to);
        message.To.AddRange(to);
        message.Cc.AddRange(cc);
        AddAll(message.Bcc, draft.Bcc);

        var builder = new BodyBuilder();
        var newBody = draft.Body ?? string.Empty;
        if (draft.IsHtml)
        {
            builder.HtmlBody = $"<div>{newBody}</div><br>\r\n{QuoteHtml(original, kind)}";
        }
        else
        {
            builder.TextBody = $"{newBody}\r\n\r\n{QuoteText(original, kind)}";
        }

        if (kind == DraftResponseKind.Forward && includeOriginalAttachments)
        {
            foreach (var attachment in original.Attachments.ToList())
                builder.Attachments.Add(attachment);
        }
        foreach (var attachment in draft.Attachments ?? [])
            MimeAttachmentBuilder.Add(builder, attachment);

        message.Body = builder.ToMessageBody();
        EnsureMessageId(message);
        return message;
    }

    /// <summary>
    /// Applies the parts of <paramref name="changes"/> that are set to <paramref name="message"/>.
    /// A new body replaces the whole body; attachments not replaced are kept.
    /// </summary>
    public static void ApplyChanges(MimeMessage message, DraftContent changes)
    {
        if (changes.Subject is not null)
            message.Subject = changes.Subject;
        if (changes.To is not null) Replace(message.To, changes.To);
        if (changes.Cc is not null) Replace(message.Cc, changes.Cc);
        if (changes.Bcc is not null) Replace(message.Bcc, changes.Bcc);

        if (changes.Body is null && changes.Attachments is null)
            return;

        var keptAttachments = changes.Attachments is null ? message.Attachments.ToList() : null;
        var content = changes.Body is not null
            ? changes
            : new DraftContent
            {
                // Keep the current body; only the attachments change.
                BodyFormat = "multipart",
                HtmlBody = message.HtmlBody,
                TextBody = message.TextBody
            };

        message.Body = BuildBody(new DraftContent
        {
            Body = content.Body,
            BodyFormat = content.BodyFormat,
            HtmlBody = content.HtmlBody,
            TextBody = content.TextBody,
            Attachments = changes.Attachments
        }, keptAttachments);
    }

    public static bool HasRecipients(MimeMessage message) =>
        message.To.Mailboxes.Any() || message.Cc.Mailboxes.Any() || message.Bcc.Mailboxes.Any();

    public static string ResponseSubject(string? subject, DraftResponseKind kind)
    {
        subject ??= string.Empty;
        var prefix = kind == DraftResponseKind.Forward ? "Fw: " : "Re: ";
        var existing = kind == DraftResponseKind.Forward ? ForwardPrefix() : ReplyPrefix();
        return existing.IsMatch(subject) ? subject : prefix + subject;
    }

    public static string TextToHtml(string text) =>
        WebUtility.HtmlEncode(text).Replace("\r\n", "\n").Replace("\n", "<br>\r\n");

    public static string HtmlToText(string html)
    {
        var text = LineBreakTags().Replace(html, "\n");
        text = Tags().Replace(text, string.Empty);
        return WebUtility.HtmlDecode(text).Trim();
    }

    private static MimeEntity BuildBody(DraftContent draft, IReadOnlyList<MimeEntity>? keepAttachments)
    {
        var builder = new BodyBuilder();
        if (draft.IsMultipart)
        {
            builder.TextBody = draft.TextBody;
            builder.HtmlBody = draft.HtmlBody;
        }
        else if (draft.IsHtml)
            builder.HtmlBody = draft.Body ?? string.Empty;
        else
            builder.TextBody = draft.Body ?? string.Empty;

        foreach (var attachment in keepAttachments ?? [])
            builder.Attachments.Add(attachment);
        foreach (var attachment in draft.Attachments ?? [])
            MimeAttachmentBuilder.Add(builder, attachment);

        return builder.ToMessageBody();
    }

    private static string QuoteHtml(MimeMessage original, DraftResponseKind kind)
    {
        var originalHtml = original.HtmlBody is { Length: > 0 } html
            ? InnerBody(html)
            : TextToHtml(original.TextBody ?? string.Empty);

        if (kind == DraftResponseKind.Forward)
        {
            var header = new StringBuilder("<div>---------- Forwarded message ---------<br>\r\n");
            header.Append("From: ").Append(WebUtility.HtmlEncode(original.From.ToString())).Append("<br>\r\n");
            header.Append("Date: ").Append(WebUtility.HtmlEncode(FormatDate(original.Date))).Append("<br>\r\n");
            header.Append("Subject: ").Append(WebUtility.HtmlEncode(original.Subject ?? string.Empty)).Append("<br>\r\n");
            header.Append("To: ").Append(WebUtility.HtmlEncode(original.To.ToString())).Append("<br>\r\n");
            if (original.Cc.Count > 0)
                header.Append("Cc: ").Append(WebUtility.HtmlEncode(original.Cc.ToString())).Append("<br>\r\n");
            header.Append("<br>\r\n</div>");
            return header + originalHtml;
        }

        return $"<div>On {WebUtility.HtmlEncode(FormatDate(original.Date))}, " +
               $"{WebUtility.HtmlEncode(original.From.ToString())} wrote:<br>\r\n</div>" +
               "<blockquote style=\"margin:0 0 0 .8ex;border-left:1px #ccc solid;padding-left:1ex\">" +
               originalHtml + "</blockquote>";
    }

    private static string QuoteText(MimeMessage original, DraftResponseKind kind)
    {
        var originalText = original.TextBody is { Length: > 0 } text
            ? text
            : HtmlToText(original.HtmlBody ?? string.Empty);

        if (kind == DraftResponseKind.Forward)
        {
            var header = new StringBuilder("---------- Forwarded message ---------\r\n");
            header.Append("From: ").Append(original.From).Append("\r\n");
            header.Append("Date: ").Append(FormatDate(original.Date)).Append("\r\n");
            header.Append("Subject: ").Append(original.Subject).Append("\r\n");
            header.Append("To: ").Append(original.To).Append("\r\n");
            if (original.Cc.Count > 0)
                header.Append("Cc: ").Append(original.Cc).Append("\r\n");
            return header.Append("\r\n").Append(originalText).ToString();
        }

        var quoted = string.Join("\r\n", originalText.Replace("\r\n", "\n").Split('\n').Select(l => "> " + l));
        return $"On {FormatDate(original.Date)}, {original.From} wrote:\r\n{quoted}";
    }

    private static string FormatDate(DateTimeOffset date) =>
        date.ToString("ddd, d MMM yyyy 'at' HH:mm zzz", CultureInfo.InvariantCulture);

    private static string InnerBody(string html)
    {
        var match = BodyContent().Match(html);
        return match.Success ? match.Groups[1].Value : html;
    }

    private static bool IsSelf(MailboxAddress? address, string? selfAddress) =>
        address is not null && selfAddress is not null
        && string.Equals(address.Address, selfAddress, StringComparison.OrdinalIgnoreCase);

    private static void AddDistinct(
        List<MailboxAddress> target, IEnumerable<MailboxAddress> addresses, string? selfAddress,
        List<MailboxAddress>? exclude = null)
    {
        foreach (var address in addresses)
        {
            if (IsSelf(address, selfAddress))
                continue;
            if (target.Concat(exclude ?? []).Any(a => string.Equals(a.Address, address.Address, StringComparison.OrdinalIgnoreCase)))
                continue;
            target.Add(address);
        }
    }

    private static IEnumerable<MailboxAddress> Parse(List<string>? addresses) =>
        (addresses ?? [])
            .Select(a => a.Trim())
            .Where(a => a.Length > 0)
            .Select(MailboxAddress.Parse);

    private static void AddAll(InternetAddressList list, List<string>? addresses) =>
        list.AddRange(Parse(addresses));

    private static void Replace(InternetAddressList list, List<string> addresses)
    {
        list.Clear();
        AddAll(list, addresses);
    }

    private static void EnsureMessageId(MimeMessage message)
    {
        if (string.IsNullOrEmpty(message.MessageId))
            message.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId();
    }

    [GeneratedRegex(@"^\s*(re|aw|sv)\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex ReplyPrefix();

    [GeneratedRegex(@"^\s*(fw|fwd)\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex ForwardPrefix();

    [GeneratedRegex(@"<\s*(br|/p|/div|/li|/tr|/h[1-6])\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreakTags();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"<body[^>]*>(.*)</body>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex BodyContent();
}
