namespace Adjutant.Core.Services;

/// <summary>
/// Thrown by a provider for a failure whose message is written for the MCP caller, such as
/// a folder that doesn't exist or an account missing required configuration. Tools pass the
/// message to the client, unlike other exceptions, whose messages stay server-side.
/// </summary>
/// <remarks>
/// The message must not contain secrets, tokens or server internals such as file paths.
/// Derives from <see cref="InvalidOperationException"/> so existing handlers keep working.
/// </remarks>
public class ProviderOperationException : InvalidOperationException
{
    public ProviderOperationException(string message)
        : base(message)
    {
    }

    public ProviderOperationException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Thrown by the draft operations when the id names a message that is not a draft, so
/// <c>update_draft</c>, <c>delete_draft</c> and <c>send_draft</c> can never act on other mail.
/// </summary>
public sealed class NotADraftException(string draftId)
    : ProviderOperationException(
        $"'{draftId}' is not a draft. update_draft, delete_draft and send_draft only work on drafts; " +
        "list them with get_emails(folder: \"drafts\").")
{
    public string DraftId { get; } = draftId;
}
