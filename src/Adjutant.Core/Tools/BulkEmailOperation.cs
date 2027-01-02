using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace Adjutant.Core.Tools;

/// <summary>Applies one change to many emails, for the <c>bulk_*</c> tools.</summary>
internal static class BulkEmailOperation
{
    private const int MaxParallel = 10;
    private const int MaxBatchSize = 50;

    /// <param name="NewEmailId">The email's ID after a move (null when unknown or on failure).</param>
    internal sealed record ItemResult(string EmailId, string AccountId, bool Success, string? Error, string? NewEmailId = null);

    /// <summary>
    /// Checks the batch and runs <paramref name="apply"/> for each email. One email that fails
    /// doesn't stop the others.
    /// </summary>
    /// <param name="action">The change to one email, for its error message, for example <c>delete email</c>.</param>
    /// <param name="bulkAction">The whole call, for the error message when all of it fails.</param>
    /// <param name="apply">Returns the email's new ID, or null when it keeps its ID.</param>
    public static async Task<(ItemResult[] Results, int Succeeded, int Failed)> RunAsync(
        BulkEmailItem[] items, IAccountRegistry accountRegistry, IProviderServiceFactory providerFactory, ILogger logger,
        string action, string bulkAction, Func<IProviderService, BulkEmailItem, Task<string?>> apply,
        CancellationToken cancellationToken)
    {
        if (items == null || items.Length == 0)
            throw new McpException("items array must not be empty");

        if (items.Length > MaxBatchSize)
            throw new McpException($"Batch size {items.Length} exceeds maximum of {MaxBatchSize}");

        if (items.Any(item => string.IsNullOrEmpty(item.AccountId) || string.IsNullOrEmpty(item.EmailId)))
            throw new McpException("Each item must have 'accountId' and 'emailId' fields");

        try
        {
            // Resolve accounts once per unique accountId
            var accounts = await ToolGuard.ResolveBulkAccountsAsync(accountRegistry, items);

            // Per call, so one slow mail server does not hold up other batches
            using var throttle = new SemaphoreSlim(MaxParallel);
            var results = await Task.WhenAll(items.Select(async item =>
            {
                await throttle.WaitAsync(cancellationToken);
                try
                {
                    var (account, error) = accounts[item.AccountId];
                    if (account is null)
                        return new ItemResult(item.EmailId, item.AccountId, false, error);

                    var newEmailId = await apply(providerFactory.GetProvider(account.Provider), item);
                    return new ItemResult(item.EmailId, item.AccountId, true, null, newEmailId);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested) // a cancelled call ends, it has no failed items
                {
                    logger.LogError(ex, "Failed to {Action}: email {EmailId} in account {AccountId}", action, item.EmailId, item.AccountId);
                    return new ItemResult(item.EmailId, item.AccountId, false, ToolGuard.DescribeItemFailure(action, ex));
                }
                finally
                {
                    throttle.Release();
                }
            }));

            var succeeded = results.Count(r => r.Success);
            logger.LogInformation("Finished {Action}: {Succeeded} of {Total} succeeded", bulkAction, succeeded, results.Length);
            return (results, succeeded, results.Length - succeeded);
        }
        catch (Exception ex) when (ex is not McpException)
        {
            logger.LogError(ex, "Failed to {Action}", bulkAction);
            throw ToolGuard.Failure(bulkAction, ex);
        }
    }
}
