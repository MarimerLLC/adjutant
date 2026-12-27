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
/// MCP tool for pinning and unpinning emails in Outlook
/// </summary>
[McpServerToolType]
public sealed class PinEmailTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    IProviderServiceFactory providerFactory,
    ILogger<PinEmailTool> logger)
{
    [McpServerTool, Description("Pin an email to the top of its folder in Outlook, or unpin it. A pin is separate from the follow-up flag (flag_email). Works on Microsoft 365 and Outlook.com accounts (emailPins in list_accounts). Find pinned emails with pinnedOnly on get_emails or search_emails.")]
    public async Task<string> PinEmail(
        [Description("Account ID that owns the email. Obtain from the accountId field returned by get_emails or search_emails.")] string accountId,
        [Description("Email message ID to pin. Obtain from the id field returned by get_emails or search_emails.")] string emailId,
        [Description("True to pin the email, false to unpin it")] bool isPinned)
    {
        logger.LogInformation("Pinning email: accountId={AccountId}, emailId={EmailId}, isPinned={IsPinned}",
            accountId, emailId, isPinned);

        ToolGuard.RequireNonEmpty(accountId, nameof(accountId));
        ToolGuard.RequireNonEmpty(emailId, nameof(emailId));
        var account = await ToolGuard.RequireAccountAsync(
            accountRegistry, accountId, AccountPermission.EmailRead);
        ToolGuard.RequireEmailPins(account);

        try
        {
            var provider = providerFactory.GetProvider(account.Provider);
            await provider.SetEmailPinAsync(accountId, emailId, isPinned, CancellationToken.None);

            var response = new
            {
                success = true,
                emailId = emailId,
                accountId = accountId,
                isPinned = isPinned,
                message = $"Email '{emailId}' {(isPinned ? "pinned" : "unpinned")} in account '{accountId}'"
            };

            logger.LogInformation("Set pin of email {EmailId} to {IsPinned} in account {AccountId}",
                emailId, isPinned, accountId);

            return JsonSerializer.Serialize(response, new JsonSerializerOptions
            {
                WriteIndented = true
            });
        }
        catch (Exception ex) when (ex is not McpException)
        {
            logger.LogError(ex, "Error in pin_email tool");
            throw ToolGuard.Failure(isPinned ? "pin email" : "unpin email", ex);
        }
    }
}
