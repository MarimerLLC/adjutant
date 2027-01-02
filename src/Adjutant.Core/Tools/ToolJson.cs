using System.Text.Json;
using Adjutant.Core.Models;

namespace Adjutant.Core.Tools;

/// <summary>The JSON that the tools return.</summary>
internal static class ToolJson
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    /// <summary>An email in a list. The body is left to <c>get_email_details</c>.</summary>
    public static object EmailListItem(EmailMessage e) => new
    {
        id = e.Id,
        accountId = e.AccountId,
        subject = e.Subject,
        from = e.From,
        receivedDateTime = e.ReceivedDateTime,
        isRead = e.IsRead,
        isFlagged = e.IsFlagged,
        isPinned = e.IsPinned,
        hasAttachments = e.HasAttachments,
        isDraft = e.IsDraft,
        draftId = e.DraftId
    };

    /// <summary>A contact in a list.</summary>
    public static object ContactListItem(Contact c) => new
    {
        id = c.Id,
        accountId = c.AccountId,
        displayName = c.DisplayName,
        addressBookName = c.AddressBookName,
        emailAddresses = c.EmailAddresses.Select(e => e.Address),
        phoneNumbers = c.PhoneNumbers.Select(p => p.Number),
        companyName = c.CompanyName,
        jobTitle = c.JobTitle
    };
}
