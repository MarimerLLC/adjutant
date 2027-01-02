using System.ComponentModel;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Adjutant.Core.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

/// <summary>
/// MCP tool for executing email list unsubscribe actions
/// </summary>
[McpServerToolType]
public sealed class UnsubscribeFromEmailTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    IProviderServiceFactory providerFactory,
    UnsubscribeExecutor unsubscribeExecutor,
    ILogger<UnsubscribeFromEmailTool> logger)
{
    [McpServerTool, Description("Unsubscribe from an email mailing list using List-Unsubscribe headers (RFC 2369/8058). Supports one-click POST, returning HTTPS link, or sending mailto unsubscribe.")]
    public async Task<string> UnsubscribeFromEmail(
        [Description("Account ID that owns the email. Obtain from the accountId field returned by get_emails or search_emails.")] string accountId,
        [Description("Email message ID. Obtain from the id field returned by get_emails or search_emails.")] string emailId,
        [Description("Unsubscribe method: 'auto' (default — tries one-click POST, then returns HTTPS link, then sends mailto), 'one-click' (RFC 8058 POST), 'https' (returns URL for user to open), or 'mailto' (sends unsubscribe email)")] string method = "auto",
        CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Unsubscribe request: accountId={AccountId}, emailId={EmailId}, method={Method}",
            accountId, emailId, method);

        ToolGuard.RequireNonEmpty(accountId, nameof(accountId));
        ToolGuard.RequireNonEmpty(emailId, nameof(emailId));
        var account = await ToolGuard.RequireAccountAsync(
            accountRegistry, accountId, AccountPermission.EmailSend);

        try
        {
            var provider = providerFactory.GetProvider(account.Provider);
            var email = await provider.GetEmailDetailsAsync(accountId, emailId, cancellationToken);

            if (email == null)
                throw new McpException($"Email '{emailId}' not found in account '{accountId}'");

            if (email.UnsubscribeInfo == null)
            {
                return ToolJson.Serialize(new
                {
                    success = false,
                    message = "This email does not contain List-Unsubscribe headers"
                });
            }

            var info = email.UnsubscribeInfo;
            var result = method.ToLowerInvariant() switch
            {
                "one-click" => await TryOneClickAsync(info, cancellationToken),
                "https" => TryHttps(info),
                "mailto" => await TryMailtoAsync(info, account, provider, cancellationToken),
                "auto" => await TryAutoAsync(info, account, provider, cancellationToken),
                _ => new Models.UnsubscribeResult
                {
                    Success = false,
                    Method = method,
                    Message = $"Unknown method '{method}'. Use 'auto', 'one-click', 'https', or 'mailto'."
                }
            };

            logger.LogInformation("Unsubscribe result for {EmailId}: success={Success}, method={Method}",
                emailId, result.Success, result.Method);

            return ToolJson.Serialize(new
            {
                result.Success,
                result.Method,
                result.Message,
                result.ErrorDetails
            });
        }
        catch (Exception ex) when (ex is not McpException)
        {
            logger.LogError(ex, "Error in unsubscribe_from_email tool");
            throw ToolGuard.Failure("unsubscribe", ex);
        }
    }

    private async Task<Models.UnsubscribeResult> TryAutoAsync(
        Models.UnsubscribeInfo info,
        Models.AccountInfo account,
        IProviderService provider,
        CancellationToken cancellationToken)
    {
        // Try one-click first (best option)
        if (info.SupportsOneClick)
        {
            var result = await unsubscribeExecutor.ExecuteOneClickAsync(info, cancellationToken);
            if (result.Success) return result;
        }

        // Fall back to HTTPS URL (return link for user)
        if (info.HttpsUrl != null)
            return TryHttps(info);

        // Fall back to mailto
        if (info.MailtoUrl != null)
            return await TryMailtoAsync(info, account, provider, cancellationToken);

        return new Models.UnsubscribeResult
        {
            Success = false,
            Method = "auto",
            Message = "No unsubscribe method available"
        };
    }

    private async Task<Models.UnsubscribeResult> TryOneClickAsync(
        Models.UnsubscribeInfo info, CancellationToken cancellationToken)
    {
        return await unsubscribeExecutor.ExecuteOneClickAsync(info, cancellationToken);
    }

    private static Models.UnsubscribeResult TryHttps(Models.UnsubscribeInfo info)
    {
        if (info.HttpsUrl == null)
        {
            return new Models.UnsubscribeResult
            {
                Success = false,
                Method = "https",
                Message = "No HTTPS unsubscribe URL available"
            };
        }

        return new Models.UnsubscribeResult
        {
            Success = true,
            Method = "https",
            Message = $"Open this URL to unsubscribe: {info.HttpsUrl}"
        };
    }

    private async Task<Models.UnsubscribeResult> TryMailtoAsync(
        Models.UnsubscribeInfo info,
        Models.AccountInfo account,
        IProviderService provider,
        CancellationToken cancellationToken)
    {
        if (info.MailtoUrl == null)
        {
            return new Models.UnsubscribeResult
            {
                Success = false,
                Method = "mailto",
                Message = "No mailto unsubscribe URL available"
            };
        }

        var parsed = UnsubscribeExecutor.ParseMailtoUrl(info.MailtoUrl);
        if (parsed == null)
        {
            return new Models.UnsubscribeResult
            {
                Success = false,
                Method = "mailto",
                Message = "Failed to parse mailto unsubscribe URL"
            };
        }

        try
        {
            var (to, subject, body) = parsed.Value;
            // A send is not stopped halfway: the caller could not tell whether the email went out.
            cancellationToken.ThrowIfCancellationRequested();
            await provider.SendEmailAsync(account.Id, to, subject, body, "text", null, null, null, null, null, CancellationToken.None);

            return new Models.UnsubscribeResult
            {
                Success = true,
                Method = "mailto",
                Message = $"Sent unsubscribe email to {to}"
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error sending mailto unsubscribe for account {AccountId}", account.Id);
            return new Models.UnsubscribeResult
            {
                Success = false,
                Method = "mailto",
                Message = "Failed to send unsubscribe email",
                ErrorDetails = ex.Message
            };
        }
    }
}
