using System.ComponentModel;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

/// <summary>
/// MCP tool for deleting multiple emails in a single batch operation
/// </summary>
[McpServerToolType]
public sealed class BulkDeleteEmailsTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    IProviderServiceFactory providerFactory,
    ILogger<BulkDeleteEmailsTool> logger)
{
    [McpServerTool, Description("Delete multiple emails in a single batch operation. More efficient than calling delete_email repeatedly.")]
    public async Task<string> BulkDeleteEmails(
        [Description("Array of emails to delete, each with 'accountId' and 'emailId'. Maximum 50 items. Obtain values from get_emails or search_emails.")] BulkEmailItem[] items,
        CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Bulk deleting emails");

        var (results, succeeded, failed) = await BulkEmailOperation.RunAsync(
            items, accountRegistry, providerFactory, logger, "delete email", "bulk delete emails",
            async (provider, item) =>
            {
                await provider.DeleteEmailAsync(item.AccountId, item.EmailId, cancellationToken);
                return null;
            },
            cancellationToken);

        return ToolJson.Serialize(new
        {
            totalRequested = results.Length,
            succeeded,
            failed,
            results = results.Select(r => new { r.EmailId, r.AccountId, r.Success, error = r.Error })
        });
    }
}
