using System.Text.RegularExpressions;
using Adjutant.Core.Prompts;
using Adjutant.Core.Tools;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Configuration;

/// <summary>What the stdio and HTTP servers offer to MCP clients.</summary>
public static partial class McpServerBuilderExtensions
{
    /// <summary>
    /// Registers the tools, the prompts and the filters that make argument errors easier to handle.
    /// Tools that need the HTTP server are added there.
    /// </summary>
    public static IMcpServerBuilder WithAdjutantTools(this IMcpServerBuilder builder) =>
        builder
            .WithTools<ListAccountsTool>()
            .WithTools<GetGuideTool>()
            .WithTools<GetEmailsTool>()
            .WithTools<GetEmailDetailsTool>()
            .WithTools<GetEmailAttachmentTool>()
            .WithTools<SearchEmailsTool>()
            .WithTools<SendEmailTool>()
            .WithTools<EmailDraftTools>()
            .WithTools<DeleteEmailTool>()
            .WithTools<MarkEmailAsReadTool>()
            .WithTools<FlagEmailTool>()
            .WithTools<PinEmailTool>()
            .WithTools<MoveEmailTool>()
            .WithTools<BulkDeleteEmailsTool>()
            .WithTools<BulkMarkEmailsAsReadTool>()
            .WithTools<BulkMoveEmailsTool>()
            .WithTools<GetContextualEmailSummaryTool>()
            .WithTools<ListCalendarsTool>()
            .WithTools<GetCalendarEventsTool>()
            .WithTools<GetCalendarEventDetailsTool>()
            .WithTools<CreateEventTool>()
            .WithTools<FindAvailableTimesTool>()
            .WithTools<DeleteEventTool>()
            .WithTools<RespondToEventTool>()
            .WithTools<GetUnsubscribeInfoTool>()
            .WithTools<UnsubscribeFromEmailTool>()
            .WithTools<UpdateEventTool>()
            .WithTools<GetContactsTool>()
            .WithTools<SearchContactsTool>()
            .WithTools<GetContactDetailsTool>()
            .WithTools<CreateContactTool>()
            .WithTools<UpdateContactTool>()
            .WithTools<DeleteContactTool>()
            .WithPrompts<CalendarPrompts>()
            .WithPrompts<EmailPrompts>()
            .WithPrompts<ContactPrompts>()
            .WithRequestFilters(filters => filters.AddCallToolFilter(DescribeMissingParameter))
            .WithStringScalarArguments();

    /// <summary>
    /// Names the parameter when a call lacks a required one. The SDK's own answer is a general error.
    /// </summary>
    private static McpRequestHandler<CallToolRequestParams, CallToolResult> DescribeMissingParameter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, cancellationToken) =>
        {
            try
            {
                return await next(request, cancellationToken);
            }
            catch (ArgumentException ex) when (ex.Message.Contains("missing a value for the required parameter"))
            {
                var match = RequiredParameter().Match(ex.Message);
                var paramName = match.Success ? match.Groups[1].Value : "a required parameter";
                throw new McpException(
                    $"Required parameter '{paramName}' was not provided to '{request.Params?.Name}'. " +
                    "Check the tool's input schema and retry the call including all required parameters.");
            }
        };

    [GeneratedRegex("required parameter '([^']+)'")]
    private static partial Regex RequiredParameter();
}
