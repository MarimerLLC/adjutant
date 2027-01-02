using System.ComponentModel;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

/// <summary>
/// MCP tool for moving multiple emails to a folder in a single batch operation
/// </summary>
[McpServerToolType]
public sealed class BulkMoveEmailsTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    IProviderServiceFactory providerFactory,
    ILogger<BulkMoveEmailsTool> logger)
{
    [McpServerTool, Description("Move multiple emails to a folder or apply labels in a single batch operation. More efficient than calling move_email repeatedly.")]
    public async Task<string> BulkMoveEmails(
        [Description("Array of emails to move, each with 'accountId' and 'emailId'. Maximum 50 items. Obtain values from get_emails or search_emails.")] BulkEmailItem[] items,
        [Description("Destination for all emails: 'archive', 'inbox', 'trash', 'spam', 'drafts' (Microsoft, IMAP), 'sentitems' (Microsoft, IMAP), or a custom folder ID (Microsoft), label ID (Google) or folder name (IMAP). Aliases: 'deleteditems'='trash', 'junkemail'='spam'.")] string destination,
        CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Bulk moving emails to {Destination}", destination);

        ToolGuard.RequireNonEmpty(destination, nameof(destination));

        var (results, succeeded, failed) = await BulkEmailOperation.RunAsync(
            items, accountRegistry, providerFactory, logger, "move email", "bulk move emails",
            (provider, item) => provider.MoveEmailAsync(item.AccountId, item.EmailId, destination, cancellationToken),
            cancellationToken);

        return ToolJson.Serialize(new
        {
            totalRequested = results.Length,
            succeeded,
            failed,
            destination,
            results = results.Select(r => new { r.EmailId, r.AccountId, r.Success, r.NewEmailId, error = r.Error })
        });
    }
}
