using System.ComponentModel;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

/// <summary>
/// MCP tool for searching emails
/// </summary>
[McpServerToolType]
public sealed class SearchEmailsTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    IProviderServiceFactory providerFactory,
    ILogger<SearchEmailsTool> logger)
{
    [McpServerTool, Description("Search emails by keyword across one or all accounts. Returns id, accountId, subject, from, receivedDateTime, isRead, isFlagged, isPinned (pinned in Outlook; null where the account has no pins), hasAttachments, isDraft, draftId (the id the draft tools take; null unless isDraft). Use get_email_details for full body content.")]
    public async Task<string> SearchEmails(
        [Description("Full-text search query (searches subject and body). Supports keywords, sender addresses, and phrases.")] string query,
        [Description("Account ID to search, or omit for all accounts. Obtain from list_accounts.")] string? accountId = null,
        [Description("Maximum number of results to return per account (default 20)")] int count = 20,
        [Description("Only return emails received on or after this date (ISO 8601 format, e.g. '2026-02-01')")] DateTime? fromDate = null,
        [Description("Only return emails received on or before this date (ISO 8601 format, e.g. '2026-02-28'). A date without a time covers that whole day.")] DateTime? toDate = null,
        [Description("Folder to search instead of the default scope: 'inbox', 'archive', 'trash', 'spam', 'drafts', 'sentitems' (aliases 'deleteditems'='trash', 'junkemail'='spam'), or a folder ID (Microsoft), label ID (Google) or folder name (IMAP). Use this to find a message after move_email.")] string? folder = null,
        [Description("If true, only return flagged emails (starred on Gmail)")] bool flaggedOnly = false,
        [Description("If true, only return emails pinned in Outlook. Works on Microsoft 365 and Outlook.com accounts (emailPins in list_accounts); other accounts are skipped.")] bool pinnedOnly = false,
        CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Searching emails: queryLength={QueryLength}, accountId={AccountId}, count={Count}, folder={Folder}, flaggedOnly={FlaggedOnly}, pinnedOnly={PinnedOnly}",
            query?.Length ?? 0, accountId, count, folder, flaggedOnly, pinnedOnly);

        if (string.IsNullOrWhiteSpace(query))
            throw new McpException("query is required");

        // A date without a time arrives as midnight without a zone, and means the whole day.
        if (toDate is { Kind: DateTimeKind.Unspecified } date && date.TimeOfDay == TimeSpan.Zero)
            toDate = date + new TimeSpan(TimeSpan.TicksPerDay - 1);

        // A failed account is reported here rather than being indistinguishable from one with no data.
        var warnings = new List<object>();

        var validAccounts = await AccountQuery.SelectEmailAccountsAsync(
            accountRegistry, accountId, pinnedOnly, warnings, logger, "search_emails");

        try
        {
            var allEmails = (await AccountQuery.RunAsync(
                validAccounts, providerFactory, warnings, logger, "search_emails", "emails",
                (provider, account) => provider.SearchEmailsAsync(
                    account.Id, query, count, fromDate, toDate, folder, flaggedOnly, pinnedOnly, cancellationToken)))
                .OrderByDescending(e => e.ReceivedDateTime)
                .ToList();

            var response = new
            {
                emails = allEmails.Select(ToolJson.EmailListItem),
                warnings = warnings.Count > 0 ? warnings : null
            };

            logger.LogInformation("Found {Count} emails matching the search from {AccountCount} accounts",
                allEmails.Count, validAccounts.Count);

            return ToolJson.Serialize(response);
        }
        catch (Exception ex) when (ex is not McpException)
        {
            logger.LogError(ex, "Error in search_emails tool");
            throw ToolGuard.Failure("search emails", ex);
        }
    }
}
