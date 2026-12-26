using System.Net;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;

namespace Adjutant.Tests.Identity;

/// <summary>
/// The console pages of an account whose provider record changed: the owner gets the review with the
/// old and the new value, and an administrator only sees that the account waits.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ProviderReviewPageTests
{
    private const string Alice = "alice@example.com";
    private const string OldHost = "imap.old.example.com";
    private const string NewHost = "imap.new.example.com";

    private AdjutantApp _app = null!;

    [TestInitialize]
    public void Setup() => _app = CreateApp(fromBeforeConfirmations: false);

    private static AdjutantApp CreateApp(bool fromBeforeConfirmations)
    {
        var confirmed = ProviderFingerprint.Confirm(new ProviderDefinition
        {
            Id = "mail", DisplayName = "Mail", Type = "imap", Settings = new() { ["imapHost"] = OldHost }
        }, DateTimeOffset.UnixEpoch);
        return new AdjutantApp(new
        {
            Adjutant = new
            {
                Providers = new[] { new { Id = "mail", DisplayName = "Company mail", Type = "imap", Settings = new { imapHost = NewHost } } },
                Accounts = new[]
                {
                    new
                    {
                        Id = "alice-mail", DisplayName = "Alice", Provider = "imap", ProviderId = "mail", Owner = Alice,
                        ConfirmedProvider = fromBeforeConfirmations ? null : new { confirmed.Fingerprint, confirmed.Settings },
                        ProviderConfig = new { username = "alice", password = "pw" }
                    }
                }
            },
            AdminAuth = new
            {
                AllowedEmails = new[] { Alice, AdjutantApp.Owner },
                Providers = new
                {
                    google = new { Authority = "https://accounts.google.com", ClientId = "test-client", ClientSecret = "test-secret" }
                }
            }
        });
    }

    [TestCleanup]
    public void Cleanup() => _app.Dispose();

    private async Task<string> GetPageAsync(string email, string path)
    {
        var browser = _app.CreateBrowser();
        await browser.Http.GetAsync($"{AdjutantApp.TestSignInPath}?email={Uri.EscapeDataString(email)}&returnUrl=/");
        using var response = await browser.Http.GetAsync(path);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, html);
        return html;
    }

    [TestMethod]
    public async Task TheOwner_SeesWhatChanged_AndTheWayToTheReview()
    {
        var review = await GetPageAsync(Alice, "/admin/ui/accounts/alice-mail/provider-review");
        StringAssert.Contains(review, OldHost);
        StringAssert.Contains(review, NewHost);
        StringAssert.Contains(review, "Confirm the new settings");

        foreach (var page in new[] { "/admin/ui", "/admin/ui/accounts/alice-mail/edit", "/admin/ui/auth/alice-mail" })
            StringAssert.Contains(await GetPageAsync(Alice, page), "/admin/ui/accounts/alice-mail/provider-review", page);
    }

    [TestMethod]
    public async Task AnAdministrator_SeesThatTheAccountWaits_ButCannotReviewItForTheOwner()
    {
        var review = await GetPageAsync(AdjutantApp.Owner, "/admin/ui/accounts/alice-mail/provider-review");
        StringAssert.Contains(review, "not found");
        Assert.IsFalse(review.Contains(OldHost) || review.Contains("Confirm the new settings"));

        StringAssert.Contains(await GetPageAsync(AdjutantApp.Owner, "/admin/ui/all-accounts"), "waiting for the owner");
        StringAssert.Contains(await GetPageAsync(AdjutantApp.Owner, "/admin/ui/providers"), "1 waiting for the owner");
        StringAssert.Contains(await GetPageAsync(AdjutantApp.Owner, "/admin/ui/providers/mail/edit"), "Company mail");
    }

    [TestMethod]
    public async Task TheFirstStartAfterAnUpgrade_ConfirmsTheCurrentRecord_SoNoAccountStops()
    {
        _app.Dispose();
        _app = CreateApp(fromBeforeConfirmations: true);

        var accounts = await GetPageAsync(Alice, "/admin/ui");

        StringAssert.Contains(accounts, "alice-mail");
        Assert.IsFalse(accounts.Contains("provider-review"));
    }
}
