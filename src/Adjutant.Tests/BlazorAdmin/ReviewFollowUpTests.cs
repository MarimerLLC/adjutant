using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using Adjutant.HttpServer.BlazorAdmin;
using Adjutant.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using Rocks;

namespace Adjutant.Tests.BlazorAdmin;

/// <summary>
/// Smaller fixes from the review of the console roles change: a JSON provider record keeps its
/// app registration, the CLI compares case-sensitive settings exactly, provider scopes reach
/// sign-in and token requests, and the console reports an account's real status.
/// </summary>
[TestClass]
public class ReviewFollowUpTests
{
    [TestMethod]
    public void SavingAJsonRecord_KeepsItsClientAndTenant()
    {
        var record = new ProviderDefinition
        {
            Id = "onedrive-files",
            DisplayName = "OneDrive files",
            Type = "json",
            Settings = new(StringComparer.OrdinalIgnoreCase) { ["clientId"] = "client-1", ["tenantId"] = "tenant-1" }
        };

        var form = ProviderFormModel.FromDefinition(record);
        form.DisplayName = "Renamed";
        var saved = form.ToDefinition();

        Assert.AreEqual("client-1", saved.Settings["clientId"]);
        Assert.AreEqual("tenant-1", saved.Settings["tenantId"]);
    }

    [TestMethod]
    public void ACliReplacement_ThatChangesOnlyTheCaseOfAUrlPath_DropsTheLink()
    {
        var record = new ProviderDefinition
        {
            Id = "dav",
            DisplayName = "DAV",
            Type = "dav",
            Settings = new(StringComparer.OrdinalIgnoreCase) { ["caldavUrl"] = "https://dav.example.com/Calendars/A/" }
        };
        var replacement = new AccountInfo
        {
            Id = "cal",
            DisplayName = "Cal",
            Provider = "dav",
            ProviderConfig = new() { ["caldavUrl"] = "https://dav.example.com/calendars/a/" }
        };

        StringAssert.Contains(AccountConfigJson.WhyProviderLinkIsDropped(replacement, record), "caldavUrl",
            "URL paths are case-sensitive, so the record would silently override the new value");
    }

    [TestMethod]
    public void ACliReplacement_WithATenantIdInAnotherCase_KeepsTheLink()
    {
        var record = new ProviderDefinition
        {
            Id = "m365",
            DisplayName = "M365",
            Type = "microsoft365",
            Settings = new(StringComparer.OrdinalIgnoreCase) { ["clientId"] = "ABC", ["tenantId"] = "Contoso.onmicrosoft.com" }
        };
        var replacement = new AccountInfo
        {
            Id = "work",
            DisplayName = "Work",
            Provider = "microsoft365",
            ProviderConfig = new() { ["clientId"] = "abc", ["tenantId"] = "contoso.onmicrosoft.com" }
        };

        Assert.IsNull(AccountConfigJson.WhyProviderLinkIsDropped(replacement, record));
    }

    [TestMethod]
    public void AccountScopes_ComeFromTheEffectiveConfig()
    {
        var limited = TestData.CreateAccount(providerConfig: new() { ["scopes"] = "Mail.Read, User.Read,Mail.Read" });
        var defaults = TestData.CreateAccount(providerConfig: new());

        CollectionAssert.AreEqual(new[] { "Mail.Read", "User.Read" }, AccountScopes.FromConfig(limited));
        Assert.IsNull(AccountScopes.FromConfig(defaults));
        CollectionAssert.AreEqual(new[] { "x" }, AccountScopes.Resolve(defaults, ["x"]));
    }

    [TestMethod]
    public async Task OutlookCom_AsksForTheScopesOfItsProviderRecord()
    {
        var account = TestData.CreateAccount(id: "acc-1", provider: "outlook.com", providerConfig: new()
        {
            ["tenantId"] = "consumers",
            ["clientId"] = "client",
            ["scopes"] = "Mail.Read"
        });
        var registry = new IAccountRegistryCreateExpectations();
        registry.Setups.GetAccountAsync("acc-1").ReturnValue(Task.FromResult<AccountInfo?>(account));

        string[]? requested = null;
        var auth = new IM365AuthenticationServiceCreateExpectations();
        auth.Setups.GetTokenSilentlyAsync(
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Validate<string[]>(scopes => { requested = scopes; return true; }),
                Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ReturnValue(Task.FromResult<string?>(null));

        var service = new OutlookComProviderService(NullLogger<OutlookComProviderService>.Instance, auth.Instance(), registry.Instance());
        await Assert.ThrowsExactlyAsync<AccountAuthenticationRequiredException>(() => service.GetCalendarEventsAsync("acc-1"));

        CollectionAssert.AreEqual(new[] { "Mail.Read" }, requested);
    }

    private sealed class Owners(params string[] disabled) : IAccountOwnerStatus
    {
        public bool IsOwnerEnabled(string owner, string organizationId) =>
            !disabled.Contains(owner, StringComparer.OrdinalIgnoreCase);
    }

    [TestMethod]
    public void TheConsoleStatus_ShowsADisabledOwner_AndAnUnusableRecord()
    {
        var owned = new AccountInfo { Id = "a", DisplayName = "A", Provider = "ics", Owner = "alice@example.com" };
        Assert.AreEqual(AccountInactiveReason.OwnerDisabled, ConsoleAccess.Status(owned, new Owners("alice@example.com")));
        Assert.AreEqual(AccountInactiveReason.Active, ConsoleAccess.Status(owned, new Owners()));

        var linked = new AccountInfo { Id = "b", DisplayName = "B", Provider = "ics", ProviderId = "missing" };
        var resolved = EffectiveProviderConfig.Resolve(linked, provider: null).Account;
        Assert.AreEqual(AccountInactiveReason.ProviderUnavailable, ConsoleAccess.Status(resolved, new Owners()));

        // An administrator's disable is reported first: only an administrator can undo it.
        var both = new AccountInfo
        {
            Id = "c", DisplayName = "C", Provider = "ics", Owner = "alice@example.com", AdminDisabled = true
        };
        Assert.AreEqual(AccountInactiveReason.AdminDisabled, ConsoleAccess.Status(both, new Owners("alice@example.com")));
    }

    [TestMethod]
    public async Task TheChangeGate_StopsWaitingWhenTheSettingNeverReloads()
    {
        var config = new TestOptionsMonitor<AdminAuthConfiguration>(new AdminAuthConfiguration());
        var gate = new ConsoleChangeGate(config, NullLogger<ConsoleChangeGate>.Instance)
        {
            ReloadTimeout = TimeSpan.FromMilliseconds(200)
        };

        var clock = System.Diagnostics.Stopwatch.StartNew();
        await gate.WaitForReloadAsync(c => c.AllowTokenLogin == false);

        Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(3), "the wait ends at the timeout");
    }

    [TestMethod]
    public async Task TheChangeGate_RunsOneChangeAtATime()
    {
        var gate = new ConsoleChangeGate(
            new TestOptionsMonitor<AdminAuthConfiguration>(new AdminAuthConfiguration()), NullLogger<ConsoleChangeGate>.Instance);
        var inside = 0;
        var most = 0;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => gate.RunAsync(async () =>
        {
            var now = Interlocked.Increment(ref inside);
            InterlockedMax(ref most, now);
            await Task.Delay(10);
            Interlocked.Decrement(ref inside);
            return true;
        }))));

        Assert.AreEqual(1, most);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value &&
               Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }
}
