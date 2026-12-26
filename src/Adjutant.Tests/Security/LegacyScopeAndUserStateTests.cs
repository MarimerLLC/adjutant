using System.Security.Claims;
using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using Adjutant.Core.Tools;
using Adjutant.HttpServer.Identity;
using Adjutant.HttpServer.Security;
using Adjutant.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Adjutant.Tests.Security;

/// <summary>
/// Who reaches the legacy shared accounts (no owner) over MCP, the one rule that decides whether
/// an account is active, and what disabling a user does to their MCP credentials.
/// </summary>
[TestClass]
public class LegacyScopeAndUserStateTests
{
    private const string Owner = "owner@example.com";
    private static readonly AccountInfo Legacy = TestData.CreateAccount(id: "legacy");
    private static readonly AccountInfo Owned = TestData.CreateAccount(id: "owned", owner: Owner);

    // ---- Legacy scope per caller kind ----

    [TestMethod]
    public void TheStdioServer_ReachesEverything()
    {
        Assert.IsTrue(McpCallerContext.Unrestricted.CanAccessAccount(Legacy));
        Assert.IsTrue(McpCallerContext.Unrestricted.CanAccessAccount(Owned));
    }

    [TestMethod]
    public void ACallerWithoutAUser_ReachesOnlyLegacyAccounts()
    {
        // A legacy key without an owner, ADJUTANT_MCP_KEY without an owner, or an anonymous
        // caller when no key is required.
        var caller = new McpCallerContext(null, "legacy-key", []);

        Assert.IsTrue(caller.CanAccessAccount(Legacy));
        Assert.IsFalse(caller.CanAccessAccount(Owned));
    }

    [TestMethod]
    public void AMember_ReachesOnlyOwnAccounts()
    {
        var caller = new McpCallerContext(Owner, "member-key", []);

        Assert.IsFalse(caller.CanAccessAccount(Legacy));
        Assert.IsTrue(caller.CanAccessAccount(Owned));
    }

    [TestMethod]
    public void AnInstanceAdmin_ReachesLegacyAccounts_ButNotOtherUsersAccounts()
    {
        var caller = new McpCallerContext("admin@example.com", "admin-key", [], IsInstanceAdmin: true);

        Assert.IsTrue(caller.CanAccessAccount(Legacy));
        Assert.IsFalse(caller.CanAccessAccount(Owned), "admin roles are control plane only");
    }

    [TestMethod]
    public void LegacyAccounts_StayInTheDefaultOrganization()
    {
        var caller = new McpCallerContext(null, "legacy-key", [], OrganizationId: "another-org");

        Assert.IsFalse(caller.CanAccessAccount(Legacy));
    }

    [TestMethod]
    public void TheMcpView_HidesLegacyAccountsFromAMember_AsIfTheyDidNotExist()
    {
        var caller = new Caller { Current = new McpCallerContext(Owner, "member-key", []) };
        var registry = new McpAccountRegistry(Registry(Legacy, Owned), caller, new Owners(),
            NullLogger<McpAccountRegistry>.Instance);

        Assert.IsNull(registry.GetAccountAsync("legacy").Result);
        CollectionAssert.AreEqual(new[] { "owned" }, registry.GetEnabledAccounts().Select(a => a.Id).ToArray());

        caller.Current = new McpCallerContext("admin@example.com", "admin-key", [], IsInstanceAdmin: true);
        CollectionAssert.AreEqual(new[] { "legacy" }, registry.GetEnabledAccounts().Select(a => a.Id).ToArray());
    }

    [TestMethod]
    public void Attachments_FromALegacyAccount_FollowTheSameRule()
    {
        var caller = new Caller { Current = new McpCallerContext("admin@example.com", "admin-key", [], IsInstanceAdmin: true) };
        var store = new InMemoryAttachmentStore(Options.Create(new AttachmentStoreOptions()),
            NullLogger<InMemoryAttachmentStore>.Instance, callerContext: caller, accounts: Registry(Legacy, Owned));

        var stored = store.Put("file.txt", null, [1, 2, 3], sourceAccountId: "legacy");
        Assert.IsNotNull(stored);
        Assert.IsNotNull(store.TryRead(stored.Id), "an admin reads an attachment from a legacy account");

        // The same user after a demotion: the legacy account, and so its attachment, is gone.
        caller.Current = new McpCallerContext("admin@example.com", "admin-key", []);
        Assert.IsNull(store.TryRead(stored.Id));
    }

    // ---- The one rule for active accounts ----

    [TestMethod]
    public void AccountActivity_ChecksEveryReason_AdminFirst()
    {
        var active = TestData.CreateAccount();
        Assert.IsTrue(AccountActivity.IsActive(active));

        Assert.AreEqual(AccountInactiveReason.Disabled, AccountActivity.Check(TestData.CreateAccount(enabled: false)));
        Assert.AreEqual(AccountInactiveReason.ProviderUnavailable, AccountActivity.Check(active.WithRuntimeState(providerUnavailable: true)));
        Assert.AreEqual(AccountInactiveReason.ProviderChanged, AccountActivity.Check(active.WithRuntimeState(providerUnconfirmed: true)));
        Assert.AreEqual(AccountInactiveReason.OwnerDisabled, AccountActivity.Check(active.WithRuntimeState(ownerDisabled: true)));

        var adminDisabled = new AccountInfo
        {
            Id = "a", DisplayName = "A", Provider = "microsoft365", AdminDisabled = true, Enabled = false
        };
        Assert.AreEqual(AccountInactiveReason.AdminDisabled, AccountActivity.Check(adminDisabled.WithRuntimeState(true, true)),
            "the administrator's decision is reported first, so the owner knows it is not theirs to undo");

        foreach (var reason in Enum.GetValues<AccountInactiveReason>())
            Assert.AreNotEqual("inactive", AccountActivity.Describe(reason));
    }

    [TestMethod]
    public void ToolGuard_GivesEachReasonItsOwnMessage()
    {
        var active = TestData.CreateAccount(id: "a");
        var messages = new[]
        {
            ToolGuard.DescribeInactiveAccount(TestData.CreateAccount(id: "a", enabled: false)),
            ToolGuard.DescribeInactiveAccount(active.WithRuntimeState(providerUnavailable: true)),
            ToolGuard.DescribeInactiveAccount(active.WithRuntimeState(providerUnconfirmed: true)),
            ToolGuard.DescribeInactiveAccount(active.WithRuntimeState(ownerDisabled: true)),
            ToolGuard.DescribeInactiveAccount(new AccountInfo { Id = "a", DisplayName = "A", Provider = "microsoft365", AdminDisabled = true })
        };

        Assert.IsNull(ToolGuard.DescribeInactiveAccount(active));
        Assert.AreEqual(5, messages.Distinct().Count());
        Assert.IsTrue(messages.All(m => m is not null && m.Contains("'a'")));
    }

    [TestMethod]
    public void TheRegistry_LeavesInactiveAccountsOutOfTheEnabledList()
    {
        var registry = Registry(
            TestData.CreateAccount(id: "on"),
            new AccountInfo { Id = "admin-off", DisplayName = "x", Provider = "microsoft365", AdminDisabled = true });

        CollectionAssert.AreEqual(new[] { "on" }, registry.GetEnabledAccounts().Select(a => a.Id).ToArray());
    }

    [TestMethod]
    public void TheMcpView_MarksTheAccountsOfADisabledOwner()
    {
        var owners = new Owners { Disabled = { Owner } };
        var caller = new Caller { Current = new McpCallerContext(Owner, "member-key", []) };
        var registry = new McpAccountRegistry(Registry(Owned), caller, owners, NullLogger<McpAccountRegistry>.Instance);

        Assert.AreEqual(0, registry.GetEnabledAccounts().Count());
        Assert.AreEqual(AccountInactiveReason.OwnerDisabled, AccountActivity.Check(registry.GetAccountAsync("owned").Result!));
    }

    // ---- A disabled user's credentials ----

    [TestMethod]
    public void ADisabledUser_LosesTheirApiKeys_AndKeysWithoutAnOwnerStillWork()
    {
        var users = new InMemoryUsers();
        var config = new AdminAuthConfiguration { AllowedEmails = [Owner] };

        Assert.IsTrue(McpApiKeyHandler.IsOwnerAllowed(Owner, config, users));
        users.Enabled[Owner] = false;
        Assert.IsFalse(McpApiKeyHandler.IsOwnerAllowed(Owner, config, users));
        Assert.IsTrue(McpApiKeyHandler.IsOwnerAllowed(null, config, users));
        Assert.IsFalse(McpApiKeyHandler.IsOwnerAllowed("gone@example.com", config, users));
    }

    [TestMethod]
    public void ADisabledUser_LosesTheirOAuthTokens()
    {
        var users = new InMemoryUsers();
        var config = new AdminAuthConfiguration { AllowedEmails = [Owner] };
        config.Providers["google"] = new AdminAuthProviderConfiguration
        {
            Authority = "https://accounts.google.com", ClientId = "id", ClientSecret = "secret"
        };
        var token = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(Claims.Subject, Owner),
            new Claim(Claims.Email, Owner),
            new Claim(AuthorizationEndpoint.ProviderClaim, "google")
        ], "OpenIddict"));

        Assert.IsTrue(RequireOwnerStillAllowed.IsStillAllowed(token, true, config, users, false));
        users.Enabled[Owner] = false;
        Assert.IsFalse(RequireOwnerStillAllowed.IsStillAllowed(token, true, config, users, false));
    }

    // ---- Helpers ----

    private static AccountRegistry Registry(params AccountInfo[] accounts) =>
        new(new TestOptionsMonitor<AdjutantConfiguration>(new AdjutantConfiguration { Accounts = [.. accounts] }),
            NullLogger<AccountRegistry>.Instance);

    private sealed class Caller : IMcpCallerContextAccessor
    {
        public required McpCallerContext Current { get; set; }
    }

    private sealed class Owners : IAccountOwnerStatus
    {
        public HashSet<string> Disabled { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool IsOwnerEnabled(string owner, string organizationId) => !Disabled.Contains(owner);
    }

    private sealed class InMemoryUsers : IAdminUserStore
    {
        public Dictionary<string, bool> Enabled { get; } = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<AdminUser> List() => [];
        public bool HasRecordedSignIn(IEnumerable<string> providers) => false;
        public AdminUser? Find(string? email) =>
            email is not null && Enabled.TryGetValue(email, out var enabled) ? new AdminUser { Email = email, Enabled = enabled } : null;
        public AdminSignInResult RecordSignIn(string email, string provider, string? subject, string? authority = null, string? clientId = null) => AdminSignInResult.FirstSignIn;
        public bool Remove(string email) => Enabled.Remove(email);
    }
}
