using System.ComponentModel;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

/// <summary>
/// MCP tool for listing calendars
/// </summary>
[McpServerToolType]
public sealed class ListCalendarsTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    IProviderServiceFactory providerFactory,
    ILogger<ListCalendarsTool> logger)
{
    [McpServerTool, Description("List all calendars from one or all accounts. Returns id, accountId, name, owner, canEdit, and isDefault for each calendar. Use the id and accountId when calling get_calendar_events or create_event to target a specific calendar.")]
    public async Task<string> ListCalendars(
        [Description("Account ID to list calendars for, or omit for all accounts. Obtain from list_accounts.")] string? accountId = null,
        CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Listing calendars: accountId={AccountId}", accountId);

        // A failed account is reported here rather than being indistinguishable from one with no data.
        var warnings = new List<object>();

        // When no account has a readable calendar, a warning says so, so that an empty list isn't
        // mistaken for an account with no calendars.
        var validAccounts = await AccountQuery.SelectAccountsAsync(
            accountRegistry, accountId, AccountPermission.CalendarRead, warnings, logger, "list_calendars", warnWhenNonePermitted: true);

        try
        {
            var allCalendars = await AccountQuery.RunAsync(
                validAccounts, providerFactory, warnings, logger, "list_calendars", "calendars",
                (provider, account) => provider.ListCalendarsAsync(account.Id, cancellationToken));

            var response = new
            {
                calendars = allCalendars.Select(c => new
                {
                    id = c.Id,
                    accountId = c.AccountId,
                    name = c.Name,
                    owner = c.Owner,
                    canEdit = c.CanEdit,
                    isDefault = c.IsDefault
                }),
                warnings = warnings.Count > 0 ? warnings : null
            };

            logger.LogInformation("Retrieved {Count} calendars from {AccountCount} accounts",
                allCalendars.Count, validAccounts.Count);

            return ToolJson.Serialize(response);
        }
        catch (Exception ex) when (ex is not McpException)
        {
            logger.LogError(ex, "Error in list_calendars tool");
            throw ToolGuard.Failure("list calendars", ex);
        }
    }
}
