using System.ComponentModel;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

/// <summary>
/// MCP tool for marking multiple emails as read or unread in a single batch operation
/// </summary>
[McpServerToolType]
public sealed class BulkMarkEmailsAsReadTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    IProviderServiceFactory providerFactory,
    ILogger<BulkMarkEmailsAsReadTool> logger)
{
    [McpServerTool, Description("Mark multiple emails as read or unread in a single batch operation. More efficient than calling mark_email_as_read repeatedly.")]
    public async Task<string> BulkMarkEmailsAsRead(
        [Description("Array of emails to mark, each with 'accountId' and 'emailId'. Maximum 50 items. Obtain values from get_emails or search_emails.")] BulkEmailItem[] items,
        [Description("True to mark as read, false to mark as unread")] bool isRead,
        CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Bulk marking emails as {ReadStatus}", isRead ? "read" : "unread");

        var (results, succeeded, failed) = await BulkEmailOperation.RunAsync(
            items, accountRegistry, providerFactory, logger, "mark email", "bulk mark emails",
            async (provider, item) =>
            {
                await provider.MarkEmailAsReadAsync(item.AccountId, item.EmailId, isRead, cancellationToken);
                return null;
            },
            cancellationToken);

        return ToolJson.Serialize(new
        {
            totalRequested = results.Length,
            succeeded,
            failed,
            isRead,
            results = results.Select(r => new { r.EmailId, r.AccountId, r.Success, error = r.Error })
        });
    }
}
