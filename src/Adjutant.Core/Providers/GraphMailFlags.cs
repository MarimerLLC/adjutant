using Microsoft.Graph;
using Microsoft.Graph.Models;

namespace Adjutant.Core.Providers;

/// <summary>
/// Follow-up flags over Microsoft Graph, shared by the Microsoft 365 and Outlook.com providers.
/// </summary>
internal static class GraphMailFlags
{
    /// <summary>Page size for a flagged-only search, which has to look past unflagged hits.</summary>
    internal const int SearchPageSize = 250;

    /// <summary>
    /// Whether the message has an open follow-up flag. A flag marked complete is not open.
    /// </summary>
    public static bool IsFlagged(Message message) =>
        message.Flag?.FlagStatus == FollowupFlagStatus.Flagged;

    /// <summary>
    /// The <c>$filter</c> for a message list ordered by <c>receivedDateTime</c>, or <c>null</c>
    /// for no filter.
    /// </summary>
    public static string? ListFilter(bool unreadOnly, bool flaggedOnly)
    {
        if (!flaggedOnly)
            return unreadOnly ? "isRead eq false" : null;

        // Graph wants each $orderby property in $filter, ahead of the others; without the
        // always-true date test it can refuse the request with InefficientFilter.
        var filter = "receivedDateTime ge 1900-01-01T00:00:00Z and flag/flagStatus eq 'flagged'";
        return unreadOnly ? filter + " and isRead eq false" : filter;
    }

    /// <summary>
    /// Picks the flagged messages out of a <c>$search</c>, which can't filter on the flag itself.
    /// Reads further pages until <paramref name="count"/> messages match or the results end
    /// (Graph stops a <c>$search</c> at 1,000 results).
    /// </summary>
    public static async Task<List<Message>> CollectFlaggedAsync(
        GraphServiceClient graph, MessageCollectionResponse? page, int count,
        DateTime? fromDate, DateTime? toDate, CancellationToken ct)
    {
        var flagged = new List<Message>();
        while (page is not null)
        {
            foreach (var message in page.Value ?? [])
            {
                var received = message.ReceivedDateTime?.UtcDateTime ?? DateTime.MinValue;
                if (!IsFlagged(message) || received < fromDate || received > toDate)
                    continue;

                flagged.Add(message);
                if (flagged.Count >= count)
                    return flagged;
            }

            page = string.IsNullOrEmpty(page.OdataNextLink)
                ? null
                : await graph.Me.Messages.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: ct);
        }
        return flagged;
    }

    public static Task SetAsync(GraphServiceClient graph, string emailId, bool isFlagged, CancellationToken ct) =>
        graph.Me.Messages[emailId].PatchAsync(new Message
        {
            Flag = new FollowupFlag
            {
                FlagStatus = isFlagged ? FollowupFlagStatus.Flagged : FollowupFlagStatus.NotFlagged
            }
        }, cancellationToken: ct);
}
