using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Adjutant.Core.Utilities;
using Ical.Net;
using Ical.Net.DataTypes;
using Microsoft.Extensions.Logging;
using IcsCalendarEvent = Ical.Net.CalendarComponents.CalendarEvent;

namespace Adjutant.Core.Providers;

/// <summary>
/// ICS feed provider service for read-only calendar access via HTTP ICS URLs.
/// Fetches and parses ICS feeds with in-memory caching.
/// </summary>
public class IcsProviderService : IIcsProviderService
{
    private readonly ILogger<IcsProviderService> _logger;
    private readonly IAccountRegistry _accountRegistry;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ConcurrentDictionary<string, CachedIcsData> _cache = new(StringComparer.OrdinalIgnoreCase);

    private const string DefaultCalendarId = "ics-feed";
    private const int DefaultCacheTtlMinutes = 5;

    private static readonly Regex MeetingUrlPattern = new(
        @"https?://(?:teams\.microsoft\.com/l/meetup-join|meet\.google\.com|zoom\.us/j|[\w.]+\.zoom\.us/j)/[^\s<>""]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public IcsProviderService(
        ILogger<IcsProviderService> logger,
        IAccountRegistry accountRegistry,
        IHttpClientFactory httpClientFactory)
    {
        _logger = logger;
        _accountRegistry = accountRegistry;
        _httpClientFactory = httpClientFactory;
        accountRegistry.OnAccountChanged(Invalidate);
    }

    /// <summary>Drops the cached feed of an account that was removed or reconfigured.</summary>
    internal void Invalidate(string accountId) => _cache.TryRemove(accountId, out _);

    #region ICS Fetching & Caching

    private async Task<Calendar> GetCalendarDataAsync(string accountId, CancellationToken cancellationToken)
    {
        var account = await _accountRegistry.GetAccountAsync(accountId);
        if (account == null)
        {
            _logger.LogError("Account {AccountId} not found in registry", accountId);
            throw new ProviderOperationException($"Account '{accountId}' not found in registry");
        }

        if (!account.ProviderConfig.TryGetValue("icsUrl", out var icsUrl))
        {
            _logger.LogError("Account {AccountId} missing icsUrl in ProviderConfig", accountId);
            throw new ProviderOperationException($"Account '{accountId}' is missing icsUrl in its configuration");
        }

        var cacheTtl = GetCacheTtl(account);

        // Check cache
        if (_cache.TryGetValue(accountId, out var cached) && cached.Account.HasSameConnection(account) &&
            DateTime.UtcNow - cached.FetchedAt < TimeSpan.FromMinutes(cacheTtl))
        {
            _logger.LogDebug("Using cached ICS data for {AccountId}", accountId);
            return cached.Calendar;
        }

        // Fetch fresh data
        try
        {
            var icsContent = await FetchIcsAsync(account, icsUrl, cancellationToken);
            var calendar = Calendar.Load(icsContent);

            var newCached = new CachedIcsData(calendar, DateTime.UtcNow, account);
            _cache[accountId] = newCached;

            _logger.LogInformation("Fetched and cached ICS data for {AccountId} ({EventCount} components)",
                accountId, calendar.Events.Count);

            return calendar;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch ICS data for {AccountId}, falling back to stale cache", accountId);

            // Fall back to stale cache if available
            if (_cache.TryGetValue(accountId, out var stale) && stale.Account.HasSameConnection(account))
            {
                _logger.LogInformation("Using stale cached ICS data for {AccountId} (fetched at {FetchedAt})",
                    accountId, stale.FetchedAt);
                return stale.Calendar;
            }

            // No cache to fall back on: surface the failure rather than an empty calendar.
            throw;
        }
    }

    /// <summary>The most redirects that one feed fetch follows.</summary>
    internal const int MaxRedirects = 5;

    /// <summary>
    /// Downloads the feed. The client does not follow redirects itself: each hop is checked
    /// here, so that the host of every hop passes the account's provider record (see
    /// <see cref="AccountInfo.IsHostAllowedByProvider"/>), not only the configured URL. The
    /// network guard checks every connection as well. A redirect from https to http is refused,
    /// as HttpClient's own redirect handling does.
    /// </summary>
    private async Task<string> FetchIcsAsync(AccountInfo account, string icsUrl, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(icsUrl, UriKind.Absolute, out var current))
            throw new ProviderOperationException($"Account '{account.Id}' has an ICS URL that is not a valid absolute URL.");

        var httpClient = _httpClientFactory.CreateClient(HttpClientName);
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!account.IsHostAllowedByProvider(current.IdnHost))
                throw new ProviderOperationException(
                    $"Account '{account.Id}': the ICS feed {(hop == 0 ? "is" : "redirects")} to host '{current.Host}', " +
                    "which its provider record does not allow. Ask an administrator to add the host to the record's allowed hosts.");

            using var response = await httpClient.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (IsRedirect(response.StatusCode))
            {
                var location = response.Headers.Location
                    ?? throw new ProviderOperationException($"Account '{account.Id}': the ICS feed redirected without a location.");
                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (current.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps)
                    throw new ProviderOperationException(
                        $"Account '{account.Id}': the ICS feed redirected from https to {next.Scheme}, which is refused.");
                if (next.Scheme != Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttp)
                    throw new ProviderOperationException(
                        $"Account '{account.Id}': the ICS feed redirected to an unsupported scheme ({next.Scheme}).");

                current = next;
                continue;
            }

            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }

        throw new ProviderOperationException($"Account '{account.Id}': the ICS feed redirected more than {MaxRedirects} times.");
    }

    /// <summary>The name of the HttpClient for ICS feeds. Its handler does not follow redirects.</summary>
    public const string HttpClientName = "IcsProvider";

    private static bool IsRedirect(System.Net.HttpStatusCode status) =>
        status is System.Net.HttpStatusCode.MovedPermanently
            or System.Net.HttpStatusCode.Found
            or System.Net.HttpStatusCode.SeeOther
            or System.Net.HttpStatusCode.TemporaryRedirect
            or System.Net.HttpStatusCode.PermanentRedirect;

    private static int GetCacheTtl(AccountInfo account)
    {
        if (account.ProviderConfig.TryGetValue("cacheTtlMinutes", out var ttlStr))
        {
            if (int.TryParse(ttlStr, out var ttl) && ttl > 0)
                return ttl;
        }
        return DefaultCacheTtlMinutes;
    }

    #endregion

    #region Calendar Operations

    public async Task<IEnumerable<CalendarInfo>> ListCalendarsAsync(
        string accountId, CancellationToken cancellationToken = default)
    {
        var account = await _accountRegistry.GetAccountAsync(accountId);
        if (account == null)
            return Enumerable.Empty<CalendarInfo>();

        return new[]
        {
            new CalendarInfo
            {
                Id = DefaultCalendarId,
                AccountId = accountId,
                Name = account.DisplayName,
                CanEdit = false,
                IsDefault = true
            }
        };
    }

    public async Task<IEnumerable<CalendarEvent>> GetCalendarEventsAsync(
        string accountId,
        string? calendarId = null,
        DateTime? startDate = null,
        DateTime? endDate = null,
        int count = 50,
        CancellationToken cancellationToken = default)
    {
        var calendar = await GetCalendarDataAsync(accountId, cancellationToken);

        var start = startDate ?? DateTime.UtcNow.Date;
        var end = endDate ?? start.AddDays(7);
        var windowStart = new DateTimeOffset(DateTime.SpecifyKind(start, DateTimeKind.Utc));
        var windowEnd = new DateTimeOffset(DateTime.SpecifyKind(end, DateTimeKind.Utc));

        var events = new List<CalendarEvent>();

        // Process VEVENTs (including recurring event expansion)
        foreach (var evt in calendar.Events)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            if (evt.RecurrenceRules?.Count > 0 || evt.RecurrenceDates?.Count > 0)
            {
                // Expand recurring events. Ical.Net 4.3.1 selects occurrences by wall-clock time
                // in the event's own zone and ignores the bounds' zone, which can be off by up
                // to 14h, so expand with a day of slack and filter on the UTC instants below.
                var occurrences = evt.GetOccurrences(
                    new CalDateTime(start.AddDays(-1), "UTC"),
                    new CalDateTime(end.AddDays(1), "UTC"));

                foreach (var occurrence in occurrences)
                {
                    var mapped = MapToCalendarEvent(evt, accountId, occurrence);
                    if (mapped != null && mapped.Start < windowEnd && mapped.End > windowStart)
                        events.Add(mapped);
                }
            }
            else
            {
                // Single event - check if it falls in range
                DateTime evtStart, evtEnd;
                if (evt.IsAllDay)
                {
                    var (allDayStart, allDayEnd) = GetAllDayDates(evt, null);
                    evtStart = allDayStart.ToDateTime(TimeOnly.MinValue);
                    evtEnd = allDayEnd.ToDateTime(TimeOnly.MinValue);
                }
                else
                {
                    evtStart = evt.DtStart?.AsUtc ?? DateTime.MinValue;
                    evtEnd = evt.DtEnd?.AsUtc ?? evtStart;
                }

                if (evtStart < end && evtEnd > start)
                {
                    var mapped = MapToCalendarEvent(evt, accountId);
                    if (mapped != null)
                        events.Add(mapped);
                }
            }
        }

        // Process VFREEBUSY components
        foreach (var fb in calendar.FreeBusy)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            foreach (var entry in fb.Entries)
            {
                var fbStart = entry.StartTime?.AsUtc ?? DateTime.MinValue;
                var fbEnd = entry.EndTime?.AsUtc ?? (entry.Duration != default
                    ? fbStart + entry.Duration
                    : fbStart.AddMinutes(30));

                if (fbStart < end && fbEnd > start)
                {
                    var status = entry.Status switch
                    {
                        FreeBusyStatus.Free => "Free",
                        FreeBusyStatus.BusyTentative => "Tentative",
                        FreeBusyStatus.BusyUnavailable => "Unavailable",
                        _ => "Busy"
                    };

                    events.Add(new CalendarEvent
                    {
                        Id = $"freebusy-{fbStart:yyyyMMddHHmmss}",
                        AccountId = accountId,
                        CalendarId = DefaultCalendarId,
                        Subject = status,
                        Start = fbStart,
                        End = fbEnd,
                        ShowAs = status.ToLowerInvariant() switch
                        {
                            "free" => "free",
                            "tentative" => "tentative",
                            _ => "busy"
                        }
                    });
                }
            }
        }

        return events
            .OrderBy(e => e.Start)
            .Take(count);
    }

    public async Task<CalendarEvent?> GetCalendarEventDetailsAsync(
        string accountId, string calendarId, string eventId,
        CancellationToken cancellationToken = default)
    {
        var calendar = await GetCalendarDataAsync(accountId, cancellationToken);

        var evt = calendar.Events.FirstOrDefault(e => e.Uid == eventId);
        if (evt == null)
            return null;

        return MapToCalendarEvent(evt, accountId);
    }

    #endregion

    #region Email Operations (Not Supported)

    public Task<IEnumerable<EmailMessage>> GetEmailsAsync(
        string accountId, int count = 20, bool unreadOnly = false, string? folder = null,
        bool flaggedOnly = false, bool pinnedOnly = false, CancellationToken cancellationToken = default)
        => Task.FromResult(Enumerable.Empty<EmailMessage>());

    public Task<IEnumerable<EmailMessage>> SearchEmailsAsync(
        string accountId, string query, int count = 20,
        DateTime? fromDate = null, DateTime? toDate = null, string? folder = null,
        bool flaggedOnly = false, bool pinnedOnly = false, CancellationToken cancellationToken = default)
        => Task.FromResult(Enumerable.Empty<EmailMessage>());

    public Task<EmailMessage?> GetEmailDetailsAsync(
        string accountId, string emailId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<EmailMessage?>(null);

    public Task<EmailAttachmentContent?> GetEmailAttachmentContentAsync(
        string accountId, string emailId, string attachmentId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<EmailAttachmentContent?>(null);

    public Task<string> SendEmailAsync(
        string accountId, string to, string subject, string body,
        string bodyFormat = "html", List<string>? cc = null,
        IReadOnlyList<OutboundEmailAttachment>? attachments = null,
        string? textBody = null,
        string? htmlBody = null,
        List<string>? bcc = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ICS provider does not support sending emails.");

    public Task<DraftWriteResult> CreateDraftAsync(
        string accountId, DraftContent draft, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ICS provider does not support email drafts.");

    public Task<DraftWriteResult> CreateResponseDraftAsync(
        string accountId, string emailId, DraftResponseKind kind, DraftContent draft,
        bool includeOriginalAttachments = true, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ICS provider does not support email drafts.");

    public Task<DraftWriteResult> UpdateDraftAsync(
        string accountId, string draftId, DraftContent changes, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ICS provider does not support email drafts.");

    public Task DeleteDraftAsync(
        string accountId, string draftId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ICS provider does not support email drafts.");

    public Task<string> SendDraftAsync(
        string accountId, string draftId, string? marker = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ICS provider does not support email drafts.");

    public Task DeleteEmailAsync(
        string accountId, string emailId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ICS provider does not support deleting emails.");

    public Task MarkEmailAsReadAsync(
        string accountId, string emailId, bool isRead,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ICS provider does not support marking emails as read.");

    public Task SetEmailFlagAsync(
        string accountId, string emailId, bool isFlagged,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ICS provider does not support flagging emails.");

    public Task<string?> MoveEmailAsync(
        string accountId, string emailId, string destinationFolder,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ICS provider does not support moving emails.");

    #endregion

    #region Calendar Write Operations (Not Supported)

    public Task<EventWriteResult> CreateEventAsync(
        string accountId, string? calendarId, string subject,
        DateTime start, DateTime end, string? location = null,
        List<string>? attendees = null, string? body = null,
        string? timeZone = null, bool isAllDay = false, string? recurrence = null, bool notifyAttendees = true,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ICS provider is read-only.");

    public Task<EventWriteResult> UpdateEventAsync(
        string accountId, string calendarId, string eventId,
        string? subject = null, DateTime? start = null, DateTime? end = null,
        string? location = null, List<string>? attendees = null,
        string? timeZone = null, bool? isAllDay = null, string? body = null, string? recurrence = null,
        bool notifyAttendees = true, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ICS provider is read-only.");

    public Task DeleteEventAsync(
        string accountId, string calendarId, string eventId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ICS provider is read-only.");

    public Task RespondToEventAsync(
        string accountId, string calendarId, string eventId, string response, string? comment = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ICS provider is read-only.");

    #endregion

    #region Contact Operations (Not Supported)

    public Task<IEnumerable<Contact>> GetContactsAsync(
        string accountId, int count = 50,
        CancellationToken cancellationToken = default)
        => Task.FromResult(Enumerable.Empty<Contact>());

    public Task<IEnumerable<Contact>> SearchContactsAsync(
        string accountId, string query, int count = 50,
        CancellationToken cancellationToken = default)
        => Task.FromResult(Enumerable.Empty<Contact>());

    public Task<Contact?> GetContactDetailsAsync(
        string accountId, string contactId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<Contact?>(null);

    public Task<string> CreateContactAsync(
        string accountId, string displayName,
        string? givenName = null, string? surname = null,
        List<string>? emailAddresses = null, List<string>? phoneNumbers = null,
        string? jobTitle = null, string? companyName = null, string? notes = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ICS provider does not support contacts.");

    public Task UpdateContactAsync(
        string accountId, string contactId,
        string? displayName = null, string? givenName = null, string? surname = null,
        List<string>? emailAddresses = null, List<string>? phoneNumbers = null,
        string? jobTitle = null, string? companyName = null, string? notes = null,
        string? etag = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ICS provider does not support contacts.");

    public Task DeleteContactAsync(
        string accountId, string contactId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ICS provider does not support contacts.");

    #endregion

    #region ICS-to-CalendarEvent Mapping

    /// <summary>
    /// Returns the floating start date and exclusive end date of an all-day event (or one of its
    /// occurrences). A missing DTEND means a one-day event (RFC 5545 §3.6.1).
    /// </summary>
    internal static (DateOnly Start, DateOnly End) GetAllDayDates(IcsCalendarEvent icsEvent, Occurrence? occurrence)
    {
        var baseStart = icsEvent.DtStart != null ? DateOnly.FromDateTime(icsEvent.DtStart.Value) : DateOnly.MinValue;
        var lengthDays = icsEvent.DtEnd != null
            ? Math.Max(1, DateOnly.FromDateTime(icsEvent.DtEnd.Value).DayNumber - baseStart.DayNumber)
            : 1;

        if (occurrence == null)
            return (baseStart, baseStart.AddDays(lengthDays));

        var start = DateOnly.FromDateTime(occurrence.Period.StartTime.Value);
        var end = occurrence.Period.EndTime != null
            ? DateOnly.FromDateTime(occurrence.Period.EndTime.Value)
            : start.AddDays(lengthDays);
        return (start, end > start ? end : start.AddDays(lengthDays));
    }

    private CalendarEvent? MapToCalendarEvent(
        IcsCalendarEvent icsEvent, string accountId, Occurrence? occurrence = null)
    {
        DateTimeOffset evtStart, evtEnd;
        DateOnly? startDate = null, endDate = null;

        if (icsEvent.IsAllDay)
        {
            // All-day (VALUE=DATE) events are floating dates: keep the date as written rather
            // than anchoring it to an instant, which would shift it in zones behind UTC.
            var (s, e) = GetAllDayDates(icsEvent, occurrence);
            startDate = s;
            endDate = e;
            evtStart = TimeZoneHelper.UtcMidnight(s);
            evtEnd = TimeZoneHelper.UtcMidnight(e);
        }
        else if (occurrence != null)
        {
            evtStart = new DateTimeOffset(occurrence.Period.StartTime.AsUtc, TimeSpan.Zero);
            var occEnd = occurrence.Period.EndTime?.AsUtc
                         ?? occurrence.Period.StartTime.AsUtc + (icsEvent.DtEnd?.AsUtc - icsEvent.DtStart?.AsUtc ?? TimeSpan.FromHours(1));
            evtEnd = new DateTimeOffset(occEnd, TimeSpan.Zero);
        }
        else
        {
            evtStart = icsEvent.DtStart != null ? new DateTimeOffset(icsEvent.DtStart.AsUtc, TimeSpan.Zero) : DateTimeOffset.MinValue;
            evtEnd = icsEvent.DtEnd != null ? new DateTimeOffset(icsEvent.DtEnd.AsUtc, TimeSpan.Zero) : evtStart;
        }

        var isAllDay = icsEvent.IsAllDay;

        // Map TRANSP -> ShowAs
        var showAs = icsEvent.Transparency switch
        {
            TransparencyType.Transparent => "free",
            _ => "busy"
        };

        // Map CLASS -> Sensitivity
        var sensitivity = icsEvent.Class?.ToUpperInvariant() switch
        {
            "PRIVATE" => "private",
            "CONFIDENTIAL" => "confidential",
            _ => "normal"
        };

        // Map PRIORITY -> Importance
        var importance = icsEvent.Priority switch
        {
            >= 1 and <= 4 => "high",
            5 => "normal",
            >= 6 and <= 9 => "low",
            _ => "normal"
        };

        // Extract online meeting URL
        string? onlineMeetingUrl = null;
        string? onlineMeetingProvider = null;
        var isOnlineMeeting = false;

        // Check X-MICROSOFT-SKYPETEAMSMEETINGURL property
        var teamsMeetingProp = icsEvent.Properties
            .FirstOrDefault(p => p.Name.Equals("X-MICROSOFT-SKYPETEAMSMEETINGURL", StringComparison.OrdinalIgnoreCase));
        if (teamsMeetingProp?.Value is string teamsUrl && !string.IsNullOrWhiteSpace(teamsUrl))
        {
            onlineMeetingUrl = teamsUrl;
            onlineMeetingProvider = "teamsForBusiness";
            isOnlineMeeting = true;
        }

        // Fall back to URL patterns in description
        if (!isOnlineMeeting && !string.IsNullOrWhiteSpace(icsEvent.Description))
        {
            var match = MeetingUrlPattern.Match(icsEvent.Description);
            if (match.Success)
            {
                onlineMeetingUrl = match.Value;
                isOnlineMeeting = true;
                onlineMeetingProvider = onlineMeetingUrl switch
                {
                    var u when u.Contains("teams.microsoft.com") => "teamsForBusiness",
                    var u when u.Contains("meet.google.com") => "googleMeet",
                    var u when u.Contains("zoom.us") => "zoom",
                    _ => null
                };
            }
        }

        // Map attendees
        var attendeeList = new List<string>();
        var attendeeDetails = new List<EventAttendee>();
        foreach (var att in icsEvent.Attendees)
        {
            var email = att.Value?.Authority ?? string.Empty;
            if (!string.IsNullOrEmpty(email))
            {
                attendeeList.Add(email);
                attendeeDetails.Add(new EventAttendee
                {
                    Email = email,
                    Name = att.CommonName ?? string.Empty,
                    ResponseStatus = MapPartStat(att.ParticipationStatus),
                    Type = att.Role?.ToUpperInvariant() switch
                    {
                        "REQ-PARTICIPANT" => "required",
                        "OPT-PARTICIPANT" => "optional",
                        "NON-PARTICIPANT" => "resource",
                        _ => "required"
                    }
                });
            }
        }

        // Organizer
        var organizerEmail = icsEvent.Organizer?.Value?.Authority ?? string.Empty;
        var organizerName = icsEvent.Organizer?.CommonName ?? string.Empty;

        // Categories
        var categories = icsEvent.Categories?.ToList() ?? new List<string>();

        // Recurrence info
        var isRecurring = icsEvent.RecurrenceRules?.Count > 0 || icsEvent.RecurrenceDates?.Count > 0;
        string? recurrencePattern = null;
        if (isRecurring && icsEvent.RecurrenceRules?.Count > 0)
        {
            var rule = icsEvent.RecurrenceRules.First();
            recurrencePattern = rule.ToString();
        }

        return new CalendarEvent
        {
            Id = icsEvent.Uid,
            AccountId = accountId,
            CalendarId = DefaultCalendarId,
            Subject = icsEvent.Summary ?? string.Empty,
            Start = evtStart,
            End = evtEnd,
            StartDate = startDate,
            EndDate = endDate,
            Location = icsEvent.Location ?? string.Empty,
            Body = icsEvent.Description ?? string.Empty,
            BodyFormat = "text",
            Organizer = organizerEmail,
            OrganizerName = organizerName,
            Attendees = attendeeList,
            AttendeeDetails = attendeeDetails,
            IsAllDay = isAllDay,
            ShowAs = showAs,
            Sensitivity = sensitivity,
            Importance = importance,
            IsCancelled = icsEvent.Status?.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase) == true,
            IsOnlineMeeting = isOnlineMeeting,
            OnlineMeetingUrl = onlineMeetingUrl,
            OnlineMeetingProvider = onlineMeetingProvider,
            IsRecurring = isRecurring,
            RecurrencePattern = recurrencePattern,
            Categories = categories,
            CreatedDateTime = icsEvent.Created?.AsUtc,
            LastModifiedDateTime = icsEvent.LastModified?.AsUtc
        };
    }

    private static string MapPartStat(string? partStat)
    {
        return partStat?.ToUpperInvariant() switch
        {
            "ACCEPTED" => "accepted",
            "TENTATIVE" => "tentative",
            "DECLINED" => "declined",
            "NEEDS-ACTION" => "notResponded",
            _ => "notResponded"
        };
    }

    #endregion

    /// <param name="Account">The account definition the feed was fetched for; the entry serves only the same account.</param>
    private sealed record CachedIcsData(Calendar Calendar, DateTime FetchedAt, AccountInfo Account);
}
