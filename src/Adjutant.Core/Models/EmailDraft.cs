namespace Adjutant.Core.Models;

/// <summary>Which kind of response draft <c>create_response_draft</c> builds.</summary>
public enum DraftResponseKind
{
    Reply,
    ReplyAll,
    Forward
}

/// <summary>
/// The content of a draft to create, or the changes to make to one. On an update, a null
/// property leaves that part of the draft as it is; a list that is set (even empty) replaces the
/// whole list.
/// </summary>
public sealed class DraftContent
{
    public List<string>? To { get; init; }
    public List<string>? Cc { get; init; }
    public List<string>? Bcc { get; init; }
    public string? Subject { get; init; }

    /// <summary>The body. For a response draft, the new text that goes above the quoted original.</summary>
    public string? Body { get; init; }

    /// <summary><c>html</c>, <c>text</c> or <c>multipart</c>; null on an update keeps the current format.</summary>
    public string? BodyFormat { get; init; }

    public string? TextBody { get; init; }
    public string? HtmlBody { get; init; }

    /// <summary>Resolved attachments (inline base64 only; stash ids are resolved by the tool).</summary>
    public IReadOnlyList<OutboundEmailAttachment>? Attachments { get; init; }

    /// <summary>
    /// The marker (category, label or keyword) that tags a draft as agent-made, or null for none.
    /// Never written as a header, because headers travel with the sent mail.
    /// </summary>
    public string? Marker { get; init; }

    public bool IsHtml => !string.Equals(BodyFormat, "text", StringComparison.OrdinalIgnoreCase);
    public bool IsMultipart => string.Equals(BodyFormat, "multipart", StringComparison.OrdinalIgnoreCase);

    /// <summary>The single body to store where the provider has no multipart/alternative.</summary>
    public string? EffectiveBody => IsMultipart ? HtmlBody ?? TextBody ?? Body : Body;
}

/// <summary>What a provider reports after writing a draft.</summary>
public sealed class DraftWriteResult
{
    /// <summary>The id <c>update_draft</c>, <c>delete_draft</c> and <c>send_draft</c> take.</summary>
    public required string DraftId { get; init; }

    /// <summary>The draft's message id, as <c>get_email_details</c> takes it.</summary>
    public required string EmailId { get; init; }

    /// <summary>A link that opens the draft in the provider's web client, or null.</summary>
    public string? WebLink { get; init; }

    /// <summary>False when a response draft could not be attached to the original's thread.</summary>
    public bool Threaded { get; init; }
}
