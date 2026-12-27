using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Graph;
using Microsoft.Graph.Models;

namespace Adjutant.Core.Providers;

/// <summary>
/// Outlook's pinned messages over Microsoft Graph, shared by the Microsoft 365 and Outlook.com
/// providers.
/// </summary>
/// <remarks>
/// Graph has no pin property. Outlook pins a message by setting the MAPI properties 0x0F01 and
/// 0x0F02 to 4500-09-01. Microsoft doesn't document this; it was checked in both directions
/// against Outlook on a Microsoft 365 mailbox in December 2026 (issue #165).
/// </remarks>
internal static class GraphMailPins
{
    private const string RenewTime = "SystemTime 0x0F02";
    private const string RenewTime2 = "SystemTime 0x0F01";
    private const string PinnedValue = "4500-09-01T00:00:00Z";

    /// <summary>
    /// The <c>$filter</c> term for pinned messages. It has to compare the value: 0x0F02 reads as
    /// the received time on a message that isn't pinned.
    /// </summary>
    internal const string Filter =
        $"singleValueExtendedProperties/Any(ep: ep/id eq '{RenewTime}' and cast(ep/value, Edm.DateTimeOffset) ge 4500-01-01T00:00:00Z)";

    /// <summary>The <c>$expand</c> that <see cref="IsPinned"/> needs.</summary>
    internal const string Expand = $"singleValueExtendedProperties($filter=id eq '{RenewTime}')";

    /// <summary>Whether a message read with <see cref="Expand"/> is pinned.</summary>
    public static bool IsPinned(Message message) =>
        // Graph writes the id back as "SystemTime 0xf02", so don't match on it.
        message.SingleValueExtendedProperties?.Any(p =>
            DateTimeOffset.TryParse(p.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var renew)
            && renew.UtcDateTime.Year >= 4500) ?? false;

    /// <summary>
    /// The IDs of the pinned messages in a folder, or in the whole mailbox when
    /// <paramref name="folderId"/> is <c>null</c>. A <c>$search</c> can't filter on the pin, and
    /// doesn't return its value reliably, so search results are matched against these.
    /// </summary>
    public static async Task<HashSet<string>> GetPinnedIdsAsync(
        GraphServiceClient graph, string? folderId, CancellationToken ct)
    {
        const int pageSize = 500;
        var page = folderId is null
            ? await graph.Me.Messages.GetAsync(config =>
            {
                config.QueryParameters.Top = pageSize;
                config.QueryParameters.Select = ["id"];
                config.QueryParameters.Filter = Filter;
            }, ct)
            : await graph.Me.MailFolders[folderId].Messages.GetAsync(config =>
            {
                config.QueryParameters.Top = pageSize;
                config.QueryParameters.Select = ["id"];
                config.QueryParameters.Filter = Filter;
            }, ct);

        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (page is not null)
        {
            ids.UnionWith((page.Value ?? []).Select(m => m.Id).OfType<string>());
            page = string.IsNullOrEmpty(page.OdataNextLink)
                ? null
                : await graph.Me.Messages.WithUrl(page.OdataNextLink).GetAsync(cancellationToken: ct);
        }
        return ids;
    }

    /// <summary>
    /// <see cref="GetPinnedIdsAsync"/> for a search that only reports the pin: a failure is logged
    /// and gives <c>null</c> (pin unknown), so it can't fail the search.
    /// </summary>
    public static async Task<HashSet<string>?> TryGetPinnedIdsAsync(
        GraphServiceClient graph, string? folderId, ILogger logger, CancellationToken ct)
    {
        try
        {
            return await GetPinnedIdsAsync(graph, folderId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read the pinned emails; the search results won't say which are pinned");
            return null;
        }
    }

    public static Task SetAsync(GraphServiceClient graph, string emailId, bool isPinned, CancellationToken ct) =>
        graph.Me.Messages[emailId].PatchAsync(new Message
        {
            SingleValueExtendedProperties =
            [
                new SingleValueLegacyExtendedProperty
                {
                    Id = RenewTime2,
                    Value = isPinned ? PinnedValue : DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
                },
                // A null value deletes the property.
                new SingleValueLegacyExtendedProperty { Id = RenewTime, Value = isPinned ? PinnedValue : null }
            ]
        }, cancellationToken: ct);
}
