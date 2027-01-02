using System.ComponentModel;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

/// <summary>
/// MCP tool for searching contacts
/// </summary>
[McpServerToolType]
public sealed class SearchContactsTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    IProviderServiceFactory providerFactory,
    ILogger<SearchContactsTool> logger)
{
    [McpServerTool, Description("Search contacts by name, email, or company for specific account or all accounts")]
    public async Task<string> SearchContacts(
        [Description("Search query string")] string query,
        [Description("Specific account ID, or omit for all accounts")] string? accountId = null,
        [Description("Number of contacts to retrieve")] int count = 50,
        CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Searching contacts: queryLength={QueryLength}, accountId={AccountId}, count={Count}",
            query?.Length ?? 0, accountId, count);

        if (string.IsNullOrWhiteSpace(query))
            throw new McpException("query is required");

        // A failed account is reported here rather than being indistinguishable from one with no data.
        var warnings = new List<object>();

        var validAccounts = await AccountQuery.SelectAccountsAsync(
            accountRegistry, accountId, AccountPermission.ContactsRead, warnings, logger, "search_contacts");

        try
        {
            var allContacts = (await AccountQuery.RunAsync(
                validAccounts, providerFactory, warnings, logger, "search_contacts", "contacts",
                (provider, account) => provider.SearchContactsAsync(account.Id, query, count, cancellationToken)))
                .OrderBy(c => c.DisplayName)
                .ToList();

            var response = new
            {
                contacts = allContacts.Select(ToolJson.ContactListItem),
                warnings = warnings.Count > 0 ? warnings : null
            };

            logger.LogInformation("Found {Count} contacts matching the search from {AccountCount} accounts",
                allContacts.Count, validAccounts.Count);

            return ToolJson.Serialize(response);
        }
        catch (Exception ex) when (ex is not McpException)
        {
            logger.LogError(ex, "Error in search_contacts tool");
            throw ToolGuard.Failure("search contacts", ex);
        }
    }
}
