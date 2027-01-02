using System.ComponentModel;
using System.Text.Json;
using Adjutant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

/// <summary>
/// MCP tool for deleting calendar events
/// </summary>
[McpServerToolType]
public sealed class DeleteEventTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    IProviderServiceFactory providerFactory,
    ILogger<DeleteEventTool> logger)
{
    [McpServerTool, Description("Delete a calendar event. Always pass accountId — without it, the account with the highest priority is used which may be wrong. Obtain eventId and accountId from get_calendar_events or get_calendar_event_details before calling this tool.")]
    public async Task<string> DeleteEvent(
        [Description("Event ID to delete. Must be obtained from get_calendar_events or get_calendar_event_details.")] string eventId,
        [Description("Account ID that owns the event. Always provide this — omitting it uses the account with the highest priority, which may not own the event.")] string? accountId = null,
        [Description("Calendar ID containing the event, or omit for default calendar")] string? calendarId = null,
        CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Deleting event: eventId={EventId}, accountId={AccountId}, calendarId={CalendarId}",
            eventId, accountId, calendarId);

        ToolGuard.RequireNonEmpty(eventId, nameof(eventId));

        // Determine which account to use
        Models.AccountInfo account;
        if (!string.IsNullOrEmpty(accountId))
        {
            account = await ToolGuard.RequireAccountAsync(
                accountRegistry, accountId, Models.AccountPermission.CalendarWrite);
        }
        else
        {
            // Only accounts that permit the write are candidates, so a scoped-out account
            // with a higher priority doesn't hijack the operation.
            var accounts = accountRegistry.GetEnabledAccounts();
            var candidates = ToolGuard.FilterByPermission(
                accounts, Models.AccountPermission.CalendarWrite, logger, "delete_event");
            var first = ToolGuard.PickDefaultAccount(candidates);
            if (first == null)
                throw new McpException("No enabled account permits delete event");
            account = first;
        }

        try
        {
            // Delete event
            var provider = providerFactory.GetProvider(account.Provider);
            await provider.DeleteEventAsync(
                account.Id, calendarId ?? "primary", eventId, cancellationToken);

            var result = new
            {
                success = true,
                message = "Event deleted successfully",
                eventId = eventId,
                accountUsed = account.Id,
                calendarUsed = calendarId ?? "default"
            };

            logger.LogInformation("Deleted event {EventId} from account {AccountId}", eventId, account.Id);

            return JsonSerializer.Serialize(result, new JsonSerializerOptions
            {
                WriteIndented = true
            });
        }
        catch (Exception ex) when (ex is not McpException)
        {
            logger.LogError(ex, "Error in delete_event tool");
            throw ToolGuard.Failure("delete event", ex);
        }
    }
}
