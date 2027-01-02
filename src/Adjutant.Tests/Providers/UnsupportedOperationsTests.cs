using Adjutant.Core.Providers;
using Adjutant.Core.Services;

namespace Adjutant.Tests.Providers;

/// <summary>
/// An operation that a provider doesn't define falls back to the interface, which throws. The
/// compiler no longer points out a missing one, so these lists do.
/// </summary>
[TestClass]
public class UnsupportedOperationsTests
{
    private static readonly string[] Contacts =
        ["CreateContactAsync", "DeleteContactAsync", "GetContactDetailsAsync", "GetContactsAsync", "SearchContactsAsync", "UpdateContactAsync"];
    private static readonly string[] CalendarWrites =
        ["CreateEventAsync", "DeleteEventAsync", "RespondToEventAsync", "UpdateEventAsync"];
    private static readonly string[] CalendarReads =
        ["GetCalendarEventDetailsAsync", "GetCalendarEventsAsync", "ListCalendarsAsync"];
    private static readonly string[] EmailReads =
        ["GetEmailAttachmentContentAsync", "GetEmailDetailsAsync", "GetEmailsAsync", "SearchEmailsAsync"];
    private static readonly string[] EmailWrites =
        ["CreateDraftAsync", "CreateResponseDraftAsync", "DeleteDraftAsync", "DeleteEmailAsync", "MarkEmailAsReadAsync",
         "MoveEmailAsync", "SendDraftAsync", "SendEmailAsync", "SetEmailFlagAsync", "UpdateDraftAsync"];
    private static readonly string[] Pins = ["SetEmailPinAsync"];

    [TestMethod]
    public void EachProvider_LeavesOutOnlyWhatItDoesNotSupport()
    {
        AssertLeavesOut<M365ProviderService>();
        AssertLeavesOut<OutlookComProviderService>();
        AssertLeavesOut<GoogleProviderService>(Pins);
        AssertLeavesOut<ExchangeEwsProviderService>(Pins, Contacts);
        AssertLeavesOut<ImapProviderService>(Pins, Contacts, CalendarReads, CalendarWrites);
        AssertLeavesOut<DavProviderService>(Pins, EmailReads, EmailWrites);
        AssertLeavesOut<IcsProviderService>(Pins, Contacts, CalendarWrites, EmailReads, EmailWrites);
        AssertLeavesOut<JsonCalendarProviderService>(Pins, CalendarWrites, EmailWrites,
            ["CreateContactAsync", "DeleteContactAsync", "UpdateContactAsync"]);
    }

    private static void AssertLeavesOut<T>(params string[][] expected) where T : IProviderService
    {
        var map = typeof(T).GetInterfaceMap(typeof(IProviderService));
        var actual = map.InterfaceMethods
            .Where((method, i) => method.IsPublic && (map.TargetMethods[i] is null || map.TargetMethods[i].DeclaringType == typeof(IProviderService)))
            .Select(m => m.Name).Order(StringComparer.Ordinal).ToArray();

        CollectionAssert.AreEqual(expected.SelectMany(e => e).Order(StringComparer.Ordinal).ToArray(), actual, typeof(T).Name);
    }
}
