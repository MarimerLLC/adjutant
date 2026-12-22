using System.ComponentModel;
using System.Text.Json;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

/// <summary>
/// MCP tool for flagging (starring) and unflagging emails
/// </summary>
[McpServerToolType]
public sealed class FlagEmailTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    IProviderServiceFactory providerFactory,
    ILogger<FlagEmailTool> logger)
{
    [McpServerTool, Description("Flag or unflag an email: the follow-up flag in Outlook and Exchange, the star in Gmail. Find flagged emails with flaggedOnly on get_emails or search_emails.")]
    public async Task<string> FlagEmail(
        [Description("Account ID that owns the email. Obtain from the accountId field returned by get_emails or search_emails.")] string accountId,
        [Description("Email message ID to flag. Obtain from the id field returned by get_emails or search_emails.")] string emailId,
        [Description("True to flag (star) the email, false to remove the flag")] bool isFlagged)
    {
        logger.LogInformation("Flagging email: accountId={AccountId}, emailId={EmailId}, isFlagged={IsFlagged}",
            accountId, emailId, isFlagged);

        ToolGuard.RequireNonEmpty(accountId, nameof(accountId));
        ToolGuard.RequireNonEmpty(emailId, nameof(emailId));
        var account = await ToolGuard.RequireAccountAsync(
            accountRegistry, accountId, AccountPermission.EmailRead);

        try
        {
            var provider = providerFactory.GetProvider(account.Provider);
            await provider.SetEmailFlagAsync(accountId, emailId, isFlagged, CancellationToken.None);

            var response = new
            {
                success = true,
                emailId = emailId,
                accountId = accountId,
                isFlagged = isFlagged,
                message = $"Email '{emailId}' {(isFlagged ? "flagged" : "unflagged")} in account '{accountId}'"
            };

            logger.LogInformation("Set flag of email {EmailId} to {IsFlagged} in account {AccountId}",
                emailId, isFlagged, accountId);

            return JsonSerializer.Serialize(response, new JsonSerializerOptions
            {
                WriteIndented = true
            });
        }
        catch (Exception ex) when (ex is not McpException)
        {
            logger.LogError(ex, "Error in flag_email tool");
            throw ToolGuard.Failure(isFlagged ? "flag email" : "unflag email", ex);
        }
    }
}
