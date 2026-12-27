using Adjutant.Core.Models;

namespace Adjutant.Core.Services;

/// <summary>
/// Base interface for all provider services (M365, Google, Outlook.com)
/// </summary>
public interface IProviderService
{
    // Email operations
    /// <param name="folder">
    /// Folder to list: an alias (<c>inbox</c>, <c>archive</c>, <c>trash</c>, <c>spam</c>,
    /// <c>drafts</c>, <c>sentitems</c>) or a provider folder ID / label ID / folder name.
    /// <c>null</c> keeps the provider's default view.
    /// </param>
    /// <param name="flaggedOnly">Only return flagged (Gmail: starred) emails.</param>
    /// <param name="pinnedOnly">
    /// Only return emails pinned in Outlook. Providers without pins throw <see cref="NotSupportedException"/>.
    /// </param>
    Task<IEnumerable<EmailMessage>> GetEmailsAsync(
        string accountId, 
        int count = 20, 
        bool unreadOnly = false,
        string? folder = null,
        bool flaggedOnly = false,
        bool pinnedOnly = false,
        CancellationToken cancellationToken = default);
    
    Task<IEnumerable<EmailMessage>> SearchEmailsAsync(
        string accountId, 
        string query, 
        int count = 20,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? folder = null,
        bool flaggedOnly = false,
        bool pinnedOnly = false,
        CancellationToken cancellationToken = default);
    
    Task<EmailMessage?> GetEmailDetailsAsync(
        string accountId,
        string emailId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches the raw bytes of one attachment on a received email.
    /// <paramref name="attachmentId"/> is the provider-side ID returned in
    /// <see cref="EmailAttachment.AttachmentId"/> by
    /// <see cref="GetEmailDetailsAsync"/>. Returns <c>null</c> if the
    /// attachment isn't found or access fails.
    /// </summary>
    Task<EmailAttachmentContent?> GetEmailAttachmentContentAsync(
        string accountId,
        string emailId,
        string attachmentId,
        CancellationToken cancellationToken = default);
    
    Task<string> SendEmailAsync(
        string accountId,
        string to,
        string subject,
        string body,
        string bodyFormat = "html",
        List<string>? cc = null,
        IReadOnlyList<OutboundEmailAttachment>? attachments = null,
        string? textBody = null,
        string? htmlBody = null,
        List<string>? bcc = null,
        CancellationToken cancellationToken = default);

    // Draft operations. Providers without email throw NotSupportedException; the tools check
    // the account's capabilities first, so that is never reached from MCP.

    /// <summary>Saves a new message to the Drafts folder without sending it.</summary>
    Task<DraftWriteResult> CreateDraftAsync(
        string accountId,
        DraftContent draft,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves a reply, reply-all or forward of <paramref name="emailId"/> as a draft, threaded with
    /// the original. <see cref="DraftContent.Body"/> goes above the provider's quoted original;
    /// <see cref="DraftContent.To"/> adds recipients (and is the only recipients for a forward).
    /// </summary>
    Task<DraftWriteResult> CreateResponseDraftAsync(
        string accountId,
        string emailId,
        DraftResponseKind kind,
        DraftContent draft,
        bool includeOriginalAttachments = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the parts of a draft that <paramref name="changes"/> sets. Throws
    /// <see cref="NotADraftException"/> when the id is not a draft.
    /// </summary>
    Task<DraftWriteResult> UpdateDraftAsync(
        string accountId,
        string draftId,
        DraftContent changes,
        CancellationToken cancellationToken = default);

    /// <summary>Discards a draft. Throws <see cref="NotADraftException"/> when the id is not a draft.</summary>
    Task DeleteDraftAsync(
        string accountId,
        string draftId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends a draft exactly as it is stored now, including edits a person made. Throws
    /// <see cref="NotADraftException"/> when the id is not a draft. Returns the sent message's id,
    /// as <c>SendEmailAsync</c> does. <paramref name="marker"/> is removed first where the
    /// provider would keep it on the sent copy.
    /// </summary>
    Task<string> SendDraftAsync(
        string accountId,
        string draftId,
        string? marker = null,
        CancellationToken cancellationToken = default);

    Task DeleteEmailAsync(
        string accountId,
        string emailId,
        CancellationToken cancellationToken = default);

    Task MarkEmailAsReadAsync(
        string accountId,
        string emailId,
        bool isRead,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets or clears the follow-up flag (Gmail: the star) on an email.
    /// </summary>
    Task SetEmailFlagAsync(
        string accountId,
        string emailId,
        bool isFlagged,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Pins an email to the top of its folder in Outlook, or unpins it. Providers without pins
    /// keep this default, which throws <see cref="NotSupportedException"/>.
    /// </summary>
    Task SetEmailPinAsync(
        string accountId,
        string emailId,
        bool isPinned,
        CancellationToken cancellationToken = default)
        => throw Providers.EmailPins.Unsupported();

    /// <returns>
    /// The message's ID after the move (IDs change on Microsoft Graph and IMAP), or
    /// <c>null</c> when the provider can't report it.
    /// </returns>
    Task<string?> MoveEmailAsync(
        string accountId,
        string emailId,
        string destinationFolder,
        CancellationToken cancellationToken = default);

    // Calendar operations
    Task<IEnumerable<CalendarInfo>> ListCalendarsAsync(
        string accountId,
        CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Returns the events that overlap [<paramref name="startDate"/>, <paramref name="endDate"/>).
    /// </summary>
    /// <param name="startDate">Start of the window as a UTC instant (the Kind is ignored).</param>
    /// <param name="endDate">End of the window (exclusive) as a UTC instant (the Kind is ignored).</param>
    /// <param name="count">Maximum number of events to return from this call, in start order.</param>
    Task<IEnumerable<CalendarEvent>> GetCalendarEventsAsync(
        string accountId,
        string? calendarId = null,
        DateTime? startDate = null,
        DateTime? endDate = null,
        int count = 50,
        CancellationToken cancellationToken = default);
    
    Task<CalendarEvent?> GetCalendarEventDetailsAsync(
        string accountId,
        string calendarId,
        string eventId,
        CancellationToken cancellationToken = default);
    
    /// <param name="recurrence">An RRULE (see <c>RecurrenceRule.Parse</c>); null for a single event.</param>
    /// <param name="notifyAttendees">Send invitations to attendees where the provider allows the choice.</param>
    Task<EventWriteResult> CreateEventAsync(
        string accountId,
        string? calendarId,
        string subject,
        DateTime start,
        DateTime end,
        string? location = null,
        List<string>? attendees = null,
        string? body = null,
        string? timeZone = null,
        bool isAllDay = false,
        string? recurrence = null,
        bool notifyAttendees = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes the given fields; null leaves a field as it is. An empty <paramref name="location"/>
    /// or <paramref name="body"/> clears it.
    /// </summary>
    /// <param name="recurrence">
    /// An RRULE to set or replace the recurrence, <c>"none"</c> to remove it, null to leave it.
    /// A recurrence change always applies to the whole series.
    /// </param>
    /// <param name="notifyAttendees">Send updates to attendees where the provider allows the choice.</param>
    Task<EventWriteResult> UpdateEventAsync(
        string accountId,
        string calendarId,
        string eventId,
        string? subject = null,
        DateTime? start = null,
        DateTime? end = null,
        string? location = null,
        List<string>? attendees = null,
        string? timeZone = null,
        bool? isAllDay = null,
        string? body = null,
        string? recurrence = null,
        bool notifyAttendees = true,
        CancellationToken cancellationToken = default);
    
    Task DeleteEventAsync(
        string accountId,
        string calendarId,
        string eventId,
        CancellationToken cancellationToken = default);

    Task RespondToEventAsync(
        string accountId,
        string calendarId,
        string eventId,
        string response,
        string? comment = null,
        CancellationToken cancellationToken = default);

    // Contact operations
    Task<IEnumerable<Contact>> GetContactsAsync(
        string accountId,
        int count = 50,
        CancellationToken cancellationToken = default);

    Task<IEnumerable<Contact>> SearchContactsAsync(
        string accountId,
        string query,
        int count = 50,
        CancellationToken cancellationToken = default);

    Task<Contact?> GetContactDetailsAsync(
        string accountId,
        string contactId,
        CancellationToken cancellationToken = default);

    Task<string> CreateContactAsync(
        string accountId,
        string displayName,
        string? givenName = null,
        string? surname = null,
        List<string>? emailAddresses = null,
        List<string>? phoneNumbers = null,
        string? jobTitle = null,
        string? companyName = null,
        string? notes = null,
        CancellationToken cancellationToken = default);

    Task UpdateContactAsync(
        string accountId,
        string contactId,
        string? displayName = null,
        string? givenName = null,
        string? surname = null,
        List<string>? emailAddresses = null,
        List<string>? phoneNumbers = null,
        string? jobTitle = null,
        string? companyName = null,
        string? notes = null,
        string? etag = null,
        CancellationToken cancellationToken = default);

    Task DeleteContactAsync(
        string accountId,
        string contactId,
        CancellationToken cancellationToken = default);
}
