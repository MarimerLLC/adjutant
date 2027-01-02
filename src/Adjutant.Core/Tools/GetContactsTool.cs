using System.ComponentModel;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

/// <summary>
/// MCP tool for getting contacts
/// </summary>
[McpServerToolType]
public sealed class GetContactsTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    IProviderServiceFactory providerFactory,
    ILogger<GetContactsTool> logger)
{
    [McpServerTool, Description("Get contacts for specific account or all accounts")]
    public async Task<string> GetContacts(
        [Description("Specific account ID, or omit for all accounts")] string? accountId = null,
        [Description("Number of contacts to retrieve")] int count = 50,
        CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Getting contacts: accountId={AccountId}, count={Count}", accountId, count);

        // A failed account is reported here rather than being indistinguishable from one with no data.
        var warnings = new List<object>();

        var validAccounts = await AccountQuery.SelectAccountsAsync(
            accountRegistry, accountId, AccountPermission.ContactsRead, warnings, logger, "get_contacts");

        try
        {
            var allContacts = (await AccountQuery.RunAsync(
                validAccounts, providerFactory, warnings, logger, "get_contacts", "contacts",
                (provider, account) => provider.GetContactsAsync(account.Id, count, cancellationToken)))
                .OrderBy(c => c.DisplayName)
                .ToList();

            var response = new
            {
                contacts = allContacts.Select(ToolJson.ContactListItem),
                warnings = warnings.Count > 0 ? warnings : null
            };

            logger.LogInformation("Retrieved {Count} contacts from {AccountCount} accounts",
                allContacts.Count, validAccounts.Count);

            return ToolJson.Serialize(response);
        }
        catch (Exception ex) when (ex is not McpException)
        {
            logger.LogError(ex, "Error in get_contacts tool");
            throw ToolGuard.Failure("get contacts", ex);
        }
    }
}
