using System.ComponentModel;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

/// <summary>
/// MCP tool for deleting contacts
/// </summary>
[McpServerToolType]
public sealed class DeleteContactTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    IProviderServiceFactory providerFactory,
    ILogger<DeleteContactTool> logger)
{
    [McpServerTool, Description("Delete a contact from a specific account")]
    public async Task<string> DeleteContact(
        [Description("Account ID (required)")] string accountId,
        [Description("Contact ID (required)")] string contactId,
        CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Deleting contact: accountId={AccountId}, contactId={ContactId}",
            accountId, contactId);

        ToolGuard.RequireNonEmpty(accountId, nameof(accountId));
        ToolGuard.RequireNonEmpty(contactId, nameof(contactId));
        var account = await ToolGuard.RequireAccountAsync(
            accountRegistry, accountId, AccountPermission.ContactsWrite);

        try
        {
            var provider = providerFactory.GetProvider(account.Provider);
            await provider.DeleteContactAsync(accountId, contactId, cancellationToken);

            var result = new
            {
                success = true,
                contactId,
                accountId
            };

            logger.LogInformation("Deleted contact {ContactId} from account {AccountId}", contactId, accountId);

            return ToolJson.Serialize(result);
        }
        catch (Exception ex) when (ex is not McpException)
        {
            logger.LogError(ex, "Error in delete_contact tool");
            throw ToolGuard.Failure("delete contact", ex);
        }
    }
}
