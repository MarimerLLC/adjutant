using Adjutant.Core.Providers;

namespace Adjutant.Tests.Providers;

[TestClass]
public class GoogleDateHeaderTests
{
    [TestMethod]
    [DataRow("Mon, 24 Aug 2026 22:45:25 +0000")]
    [DataRow("Mon, 24 Aug 2026 17:45:25 -0500")]
    [DataRow("Tue, 25 Aug 2026 00:45:25 +0200")]
    [DataRow("24 Aug 2026 22:45:25 GMT")]
    [DataRow("Mon, 24 Aug 2026 22:45:25 +0000 (UTC)")]
    [DataRow("Mon, 24 Aug 2026 22:45:25 +0000 (GMT)")]
    [DataRow("Mon, 24 Aug 2026 15:45:25 -0700 (PDT)")]
    [DataRow("Mon, 24 Aug 2026 22:45:25 UT")]
    [DataRow("Mon, 24 Aug 2026 17:45:25 EST")]
    public void ParseDateHeader_HonorsHeaderOffset(string header)
    {
        var result = GoogleProviderService.ParseDateHeader(header);

        Assert.AreEqual(DateTimeKind.Utc, result.Kind);
        Assert.AreEqual(new DateTime(2026, 8, 24, 22, 45, 25, DateTimeKind.Utc), result);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("not a date")]
    public void ParseDateHeader_Unparseable_ReturnsMinValue(string? header)
    {
        Assert.AreEqual(DateTime.MinValue, GoogleProviderService.ParseDateHeader(header));
    }

    [TestMethod]
    public void GetReceivedDate_PrefersInternalDateOverHeader()
    {
        var received = new DateTime(2026, 8, 24, 22, 45, 25, DateTimeKind.Utc);
        var internalDate = new DateTimeOffset(received).ToUnixTimeMilliseconds();

        var result = GoogleProviderService.GetReceivedDate(internalDate, "Mon, 24 Aug 2026 10:00:00 +0000");

        Assert.AreEqual(DateTimeKind.Utc, result.Kind);
        Assert.AreEqual(received, result);
    }

    [TestMethod]
    public void GetReceivedDate_WithoutInternalDate_UsesHeader()
    {
        var result = GoogleProviderService.GetReceivedDate(null, "Mon, 24 Aug 2026 22:45:25 +0000 (UTC)");

        Assert.AreEqual(new DateTime(2026, 8, 24, 22, 45, 25, DateTimeKind.Utc), result);
    }
}
