using System.Net;
using System.Text.RegularExpressions;
using Adjutant.Core.Models;
using Adjutant.Core.Security;
using Adjutant.HttpServer.BlazorAdmin;
using Microsoft.Extensions.DependencyInjection;

namespace Adjutant.Tests.Identity;

/// <summary>
/// The move from accounts and keys without an owner to owned ones: an administrator can take a key
/// for themselves only, and the console says what is missing and what stops working.
/// </summary>
[TestClass]
[DoNotParallelize]
public class LegacyKeyPagesTests
{
    private const string Member = "member@example.com";

    private static readonly Regex ClaimButton = new(@"Assign to me\s*</button>");

    private static readonly ConsoleActor Admin = new(AdjutantApp.Owner, UserRole.InstanceAdmin, IsTokenSession: false);

    private static McpApiKey Key(string? owner = null, string[]? accounts = null) =>
        new() { Id = "k_1", Label = "agent", Hash = "", Owner = owner, AllowedAccounts = accounts };

    [TestMethod]
    public void OnlyAnAdministratorWithAnAddress_CanTakeAKey_AndOnlyOneWithoutAnOwner()
    {
        Assert.IsTrue(ConsoleAccess.CanClaimKey(Admin, Key()));

        Assert.IsFalse(ConsoleAccess.CanClaimKey(null, Key()));
        Assert.IsFalse(ConsoleAccess.CanClaimKey(new ConsoleActor(Member, UserRole.Member, false), Key()));
        Assert.IsFalse(ConsoleAccess.CanClaimKey(ConsoleActor.TokenAdmin, Key()), "the admin token has no address");
        Assert.IsFalse(ConsoleAccess.CanClaimKey(Admin, Key(owner: Member)));
        Assert.IsFalse(ConsoleAccess.CanClaimKey(Admin, Key(owner: AdjutantApp.Owner)));
        Assert.IsFalse(ConsoleAccess.CanClaimKey(Admin, Key() with { RevokedUtc = DateTimeOffset.UnixEpoch }));
        Assert.IsFalse(ConsoleAccess.CanClaimKey(Admin, Key() with { OrganizationId = "other" }));
    }

    [TestMethod]
    public void OnlyKeysWhoseScopeHasTheAccount_LoseIt()
    {
        var all = Key() with { Id = "all" };
        var listed = Key(accounts: ["MAIL"]) with { Id = "listed" };
        var other = Key(accounts: ["calendar"]) with { Id = "other" };

        CollectionAssert.AreEqual(new[] { "all", "listed" },
            ConsoleAccess.KeysThatLoseAccount([all, listed, other], "mail").Select(k => k.Id).ToArray());
    }

    [TestMethod]
    public void ATakenKey_ReachesTheOwnersAndTheLegacyAccounts_ButNotAnotherUsers()
    {
        var legacy = new AccountInfo { Id = "a", DisplayName = "a", Provider = "imap", ProviderConfig = [] };
        var mine = new AccountInfo { Id = "b", DisplayName = "b", Provider = "imap", Owner = AdjutantApp.Owner, ProviderConfig = [] };
        var members = new AccountInfo { Id = "c", DisplayName = "c", Provider = "imap", Owner = Member, ProviderConfig = [] };

        var before = new McpCallerContext(null, "k_1", []);
        Assert.IsTrue(before.CanAccessAccount(legacy));
        Assert.IsFalse(before.CanAccessAccount(mine));

        var after = new McpCallerContext(AdjutantApp.Owner, "k_1", [], IsInstanceAdmin: true);
        Assert.IsTrue(after.CanAccessAccount(legacy));
        Assert.IsTrue(after.CanAccessAccount(mine));
        Assert.IsFalse(after.CanAccessAccount(members));
    }

    [TestMethod]
    public async Task TheAdministratorSeesAssignToMe_AMemberDoesNot()
    {
        using var app = CreateApp();
        app.Services.GetRequiredService<IAdminUserStore>().SetRole(Member, UserRole.Member);
        var keys = app.Services.GetRequiredService<IMcpKeyStore>();
        var (legacy, _) = keys.Create("legacy agent");

        StringAssert.Matches(await GetPageAsync(app, AdjutantApp.Owner, "/admin/ui/access"), ClaimButton);
        var member = await GetPageAsync(app, Member, "/admin/ui/access");
        Assert.IsFalse(member.Contains("Assign to me") || member.Contains("legacy agent"));

        foreach (var key in keys.ListUsableWithoutOwner())
            keys.Claim(key.Id, AdjutantApp.Owner);
        Assert.AreEqual(AdjutantApp.Owner, keys.List().Single(k => k.Id == legacy.Id).Owner);
        var page = await GetPageAsync(app, AdjutantApp.Owner, "/admin/ui/access");
        StringAssert.Contains(page, "legacy agent");
        StringAssert.DoesNotMatch(page, ClaimButton, "an owned key has no such button");
    }

    [TestMethod]
    public async Task TheEditPageOfALegacyAccount_SaysThatAProviderRecordIsMissing_UntilThereIsOne()
    {
        using (var app = CreateApp())
        {
            var page = await GetPageAsync(app, AdjutantApp.Owner, "/admin/ui/accounts/old-mail/edit");
            StringAssert.Contains(page, "/admin/ui/providers/add");
            StringAssert.Contains(page, "IMAP/SMTP");
        }

        using (var app = CreateApp(new { Id = "mail", DisplayName = "Mail servers", Type = "imap", AllowedHosts = new[] { "imap.example.com", "smtp.example.com" } }))
        {
            var page = await GetPageAsync(app, AdjutantApp.Owner, "/admin/ui/accounts/old-mail/edit");
            Assert.IsFalse(page.Contains("/admin/ui/providers/add"));
            StringAssert.Contains(page, "Mail servers");
        }
    }

    private static AdjutantApp CreateApp(params object[] providers) => new(new
    {
        Adjutant = new
        {
            Providers = providers,
            Accounts = new[]
            {
                new
                {
                    Id = "old-mail", DisplayName = "Old mail", Provider = "imap",
                    ProviderConfig = new { imapHost = "imap.example.com", smtpHost = "smtp.example.com", username = "user", password = "pw" }
                }
            }
        },
        AdminAuth = new
        {
            AllowedEmails = new[] { AdjutantApp.Owner, Member },
            Providers = new
            {
                google = new { Authority = "https://accounts.google.com", ClientId = "test-client", ClientSecret = "test-secret" }
            }
        }
    });

    private static async Task<string> GetPageAsync(AdjutantApp app, string email, string path)
    {
        var browser = app.CreateBrowser();
        await browser.Http.GetAsync($"{AdjutantApp.TestSignInPath}?email={Uri.EscapeDataString(email)}&returnUrl=/");
        using var response = await browser.Http.GetAsync(path);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, html);
        return html;
    }
}
