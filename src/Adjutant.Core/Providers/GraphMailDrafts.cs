using System.Net;
using System.Text.RegularExpressions;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Microsoft.Graph;
using Microsoft.Graph.Models;
using Microsoft.Graph.Models.ODataErrors;
using CreateForwardBody = Microsoft.Graph.Me.Messages.Item.CreateForward.CreateForwardPostRequestBody;
using CreateReplyAllBody = Microsoft.Graph.Me.Messages.Item.CreateReplyAll.CreateReplyAllPostRequestBody;
using CreateReplyBody = Microsoft.Graph.Me.Messages.Item.CreateReply.CreateReplyPostRequestBody;

namespace Adjutant.Core.Providers;

/// <summary>
/// Draft operations over Microsoft Graph, shared by the Microsoft 365 and Outlook.com
/// providers. A Graph draft's id is its message id, and Graph gives each one a webLink.
/// </summary>
internal static partial class GraphMailDrafts
{
    private static readonly string[] DraftSelect =
        ["id", "isDraft", "webLink", "categories", "toRecipients", "ccRecipients", "bccRecipients", "conversationId"];

    public static async Task<DraftWriteResult> CreateAsync(
        GraphServiceClient graph, DraftContent draft, CancellationToken ct)
    {
        var message = new Message
        {
            Subject = draft.Subject ?? string.Empty,
            Body = new ItemBody
            {
                Content = draft.EffectiveBody ?? string.Empty,
                ContentType = draft.IsHtml ? BodyType.Html : BodyType.Text
            },
        };
        // Kiota's backing store serializes every property that was assigned, null included, and
        // Graph rejects "ccRecipients": null (UnableToDeserializePostBody). Set only real values.
        if (draft.To is { Count: > 0 })
            message.ToRecipients = Recipients(draft.To);
        if (draft.Cc is { Count: > 0 })
            message.CcRecipients = Recipients(draft.Cc);
        if (draft.Bcc is { Count: > 0 })
            message.BccRecipients = Recipients(draft.Bcc);
        if (draft.Marker is not null)
            message.Categories = [draft.Marker];
        if (draft.Attachments is { Count: > 0 })
            message.Attachments = GraphAttachmentBuilder.Build(draft.Attachments);

        // POST /me/messages saves to Drafts and sends nothing.
        var created = await graph.Me.Messages.PostAsync(message, cancellationToken: ct)
            ?? throw new ProviderOperationException("Graph did not return the created draft.");

        return Result(created, threaded: false);
    }

    public static async Task<DraftWriteResult> CreateResponseAsync(
        GraphServiceClient graph, string emailId, DraftResponseKind kind, DraftContent draft,
        bool includeOriginalAttachments, CancellationToken ct)
    {
        var original = graph.Me.Messages[emailId];
        Message? created = kind switch
        {
            DraftResponseKind.Reply => await original.CreateReply.PostAsync(new CreateReplyBody(), cancellationToken: ct),
            DraftResponseKind.ReplyAll => await original.CreateReplyAll.PostAsync(new CreateReplyAllBody(), cancellationToken: ct),
            _ => await original.CreateForward.PostAsync(new CreateForwardBody(), cancellationToken: ct)
        };
        if (created?.Id is null)
            throw new ProviderOperationException("Graph did not return the response draft.");

        // createReply's comment takes text only, so the new body is patched in above the quote
        // that Graph produced.
        var patch = new Message
        {
            Body = new ItemBody
            {
                Content = PrependToQuotedBody(created.Body, draft.Body ?? string.Empty, draft.IsHtml),
                ContentType = created.Body?.ContentType ?? BodyType.Html
            }
        };
        if (draft.To is { Count: > 0 })
            patch.ToRecipients = Merge(created.ToRecipients, draft.To);
        if (draft.Cc is { Count: > 0 })
            patch.CcRecipients = Merge(created.CcRecipients, draft.Cc);
        if (draft.Bcc is { Count: > 0 })
            patch.BccRecipients = Recipients(draft.Bcc);
        if (draft.Marker is not null)
            patch.Categories = [draft.Marker];

        var draftRef = graph.Me.Messages[created.Id];
        await draftRef.PatchAsync(patch, cancellationToken: ct);

        if (kind == DraftResponseKind.Forward && !includeOriginalAttachments)
            await DeleteAllAttachmentsAsync(graph, created.Id, ct);

        if (draft.Attachments is { Count: > 0 })
        {
            foreach (var attachment in GraphAttachmentBuilder.Build(draft.Attachments))
                await draftRef.Attachments.PostAsync(attachment, cancellationToken: ct);
        }

        var stored = await GetDraftAsync(graph, created.Id, ct);
        return Result(stored, threaded: !string.IsNullOrEmpty(stored.ConversationId));
    }

    public static async Task<DraftWriteResult> UpdateAsync(
        GraphServiceClient graph, string draftId, DraftContent changes, CancellationToken ct)
    {
        var current = await RequireDraftAsync(graph, draftId, ct);

        var patch = new Message();
        if (changes.Subject is not null) patch.Subject = changes.Subject;
        if (changes.Body is not null)
        {
            patch.Body = new ItemBody
            {
                Content = changes.Body,
                ContentType = changes.IsHtml ? BodyType.Html : BodyType.Text
            };
        }
        if (changes.To is not null) patch.ToRecipients = Recipients(changes.To);
        if (changes.Cc is not null) patch.CcRecipients = Recipients(changes.Cc);
        if (changes.Bcc is not null) patch.BccRecipients = Recipients(changes.Bcc);

        var draftRef = graph.Me.Messages[draftId];
        await draftRef.PatchAsync(patch, cancellationToken: ct);

        if (changes.Attachments is not null)
        {
            await DeleteAllAttachmentsAsync(graph, draftId, ct);
            if (changes.Attachments.Count > 0)
            {
                foreach (var attachment in GraphAttachmentBuilder.Build(changes.Attachments))
                    await draftRef.Attachments.PostAsync(attachment, cancellationToken: ct);
            }
        }

        return Result(current, threaded: !string.IsNullOrEmpty(current.ConversationId));
    }

    public static async Task DeleteAsync(GraphServiceClient graph, string draftId, CancellationToken ct)
    {
        await RequireDraftAsync(graph, draftId, ct);
        await graph.Me.Messages[draftId].DeleteAsync(cancellationToken: ct);
    }

    public static async Task<string> SendAsync(
        GraphServiceClient graph, string draftId, string? marker, CancellationToken ct)
    {
        // Re-read the draft as stored, so edits made by hand are what goes out.
        var draft = await RequireDraftAsync(graph, draftId, ct);
        RequireRecipients(draftId, draft.ToRecipients, draft.CcRecipients, draft.BccRecipients);

        // Categories stay on the sent copy; the marker is only for finding drafts.
        if (marker is not null && draft.Categories?.Contains(marker, StringComparer.OrdinalIgnoreCase) == true)
        {
            await graph.Me.Messages[draftId].PatchAsync(new Message
            {
                Categories = draft.Categories.Where(c => !string.Equals(c, marker, StringComparison.OrdinalIgnoreCase)).ToList()
            }, cancellationToken: ct);
        }

        await graph.Me.Messages[draftId].Send.PostAsync(cancellationToken: ct);
        return draftId;
    }

    internal static void RequireRecipients(
        string draftId, List<Recipient>? to, List<Recipient>? cc, List<Recipient>? bcc)
    {
        if ((to?.Count ?? 0) + (cc?.Count ?? 0) + (bcc?.Count ?? 0) == 0)
            throw new ProviderOperationException(
                $"Draft '{draftId}' has no recipients. Add them with update_draft before sending.");
    }

    private static async Task<Message> GetDraftAsync(GraphServiceClient graph, string id, CancellationToken ct) =>
        await graph.Me.Messages[id].GetAsync(c => c.QueryParameters.Select = DraftSelect, ct)
        ?? throw new ProviderOperationException($"Draft '{id}' was not found.");

    private static async Task<Message> RequireDraftAsync(GraphServiceClient graph, string id, CancellationToken ct)
    {
        Message message;
        try
        {
            message = await GetDraftAsync(graph, id, ct);
        }
        catch (ODataError ex) when (ex.ResponseStatusCode == 404)
        {
            throw new ProviderOperationException($"Draft '{id}' was not found.", ex);
        }

        if (message.IsDraft != true)
            throw new NotADraftException(id);
        return message;
    }

    private static async Task DeleteAllAttachmentsAsync(GraphServiceClient graph, string messageId, CancellationToken ct)
    {
        var page = await graph.Me.Messages[messageId].Attachments.GetAsync(
            c => c.QueryParameters.Select = ["id"], ct);
        foreach (var attachment in page?.Value ?? [])
        {
            if (attachment.Id is not null)
                await graph.Me.Messages[messageId].Attachments[attachment.Id].DeleteAsync(cancellationToken: ct);
        }
    }

    private static DraftWriteResult Result(Message message, bool threaded) => new()
    {
        DraftId = message.Id!,
        EmailId = message.Id!,
        WebLink = message.WebLink,
        Threaded = threaded
    };

    private static List<Recipient>? Recipients(List<string>? addresses) =>
        addresses?
            .Select(a => a.Trim())
            .Where(a => a.Length > 0)
            .Select(a => new Recipient { EmailAddress = new EmailAddress { Address = a } })
            .ToList();

    private static List<Recipient> Merge(List<Recipient>? existing, List<string> added)
    {
        var result = existing?.ToList() ?? [];
        foreach (var recipient in Recipients(added) ?? [])
        {
            if (!result.Any(r => string.Equals(r.EmailAddress?.Address, recipient.EmailAddress?.Address, StringComparison.OrdinalIgnoreCase)))
                result.Add(recipient);
        }
        return result;
    }

    /// <summary>
    /// Puts the new text above the quoted original that Graph wrote into a response draft. An
    /// HTML quote gets the text inside its <c>&lt;body&gt;</c>; a plain-text one gets it on top.
    /// </summary>
    internal static string PrependToQuotedBody(ItemBody? quoted, string newBody, bool newBodyIsHtml)
    {
        var existing = quoted?.Content ?? string.Empty;
        if (quoted?.ContentType == BodyType.Text)
        {
            var text = newBodyIsHtml ? DraftMimeBuilder.HtmlToText(newBody) : newBody;
            return string.IsNullOrEmpty(existing) ? text : $"{text}\r\n\r\n{existing}";
        }

        var html = newBodyIsHtml ? newBody : DraftMimeBuilder.TextToHtml(newBody);
        var block = $"<div>{html}</div>";
        var match = BodyTag().Match(existing);
        return match.Success
            ? existing.Insert(match.Index + match.Length, block)
            : block + existing;
    }

    [GeneratedRegex("<body[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BodyTag();
}
