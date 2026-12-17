using Adjutant.Auth;
using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Tests.Helpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Adjutant.Tests.Auth;

/// <summary>
/// The administrator's state of an account in the config file: the admin disable, which the
/// owner cannot clear, and the owner of a legacy account, which is given once.
/// </summary>
[TestClass]
[DoNotParallelize]
public class AccountAdminStateTests
{
    private string _tempDir = "";
    private string? _originalEnv;

    [TestInitialize]
    public void Setup()
    {
        _originalEnv = Environment.GetEnvironmentVariable(ConfigurationPaths.ConfigEnvVariable);
        _tempDir = Path.Combine(Path.GetTempPath(), "adjutant-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        Environment.SetEnvironmentVariable(ConfigurationPaths.ConfigEnvVariable, _tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Environment.SetEnvironmentVariable(ConfigurationPaths.ConfigEnvVariable, _originalEnv);
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory isn't worth failing a test over.
        }
    }

    private static AccountConfigurationService CreateService() => new(NullLogger<AccountConfigurationService>.Instance);

    [TestMethod]
    public async Task AdminDisable_IsStored_WithWhoAndWhen()
    {
        var service = CreateService();
        await service.AddAccountAsync(TestData.CreateAccount(id: "acc", owner: "member@example.com"));

        await service.SetAdminDisabledAsync("acc", true, "user-123456789abc");

        var stored = (await service.GetAccountFromConfigAsync("acc"))!;
        Assert.IsTrue(stored.AdminDisabled);
        Assert.AreEqual("user-123456789abc", stored.AdminDisabledBy);
        Assert.IsNotNull(stored.AdminDisabledUtc);
        Assert.IsFalse(AccountActivity.IsActive(stored));
    }

    [TestMethod]
    public async Task AnUpdateByTheOwner_CannotClearTheAdminDisable()
    {
        var service = CreateService();
        await service.AddAccountAsync(TestData.CreateAccount(id: "acc", owner: "member@example.com"));
        await service.SetAdminDisabledAsync("acc", true, "user-123456789abc");

        // The edit form sends the account without the admin fields.
        await service.UpdateAccountAsync(TestData.CreateAccount(id: "acc", displayName: "Renamed", owner: "member@example.com"));

        var stored = (await service.GetAccountFromConfigAsync("acc"))!;
        Assert.AreEqual("Renamed", stored.DisplayName);
        Assert.IsTrue(stored.AdminDisabled);
        Assert.AreEqual("user-123456789abc", stored.AdminDisabledBy);
    }

    [TestMethod]
    public async Task AnUpdate_CannotSetTheAdminDisableEither()
    {
        var service = CreateService();
        await service.AddAccountAsync(TestData.CreateAccount(id: "acc", owner: "member@example.com"));

        var update = new AccountInfo
        {
            Id = "acc", Owner = "member@example.com", DisplayName = "x", Provider = "microsoft365",
            AdminDisabled = true, ProviderConfig = TestData.CreateAccount().ProviderConfig
        };
        await service.UpdateAccountAsync(update);

        Assert.IsFalse((await service.GetAccountFromConfigAsync("acc"))!.AdminDisabled);
    }

    [TestMethod]
    public async Task ClearingTheAdminDisable_RemovesItsFields()
    {
        var service = CreateService();
        await service.AddAccountAsync(TestData.CreateAccount(id: "acc"));
        await service.SetAdminDisabledAsync("acc", true, "admin-token");

        await service.SetAdminDisabledAsync("acc", false, "admin-token");

        var stored = (await service.GetAccountFromConfigAsync("acc"))!;
        Assert.IsFalse(stored.AdminDisabled);
        Assert.IsNull(stored.AdminDisabledBy);
        Assert.IsNull(stored.AdminDisabledUtc);
    }

    [TestMethod]
    public async Task AssignOwner_GivesALegacyAccountItsOwner_Once()
    {
        var service = CreateService();
        await service.AddAccountAsync(TestData.CreateAccount(id: "legacy"));

        await service.AssignOwnerAsync("legacy", "Member@Example.com");

        Assert.AreEqual("member@example.com", (await service.GetAccountFromConfigAsync("legacy"))!.Owner);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.AssignOwnerAsync("legacy", "other@example.com"));
        Assert.AreEqual("member@example.com", (await service.GetAccountFromConfigAsync("legacy"))!.Owner);
    }

    [TestMethod]
    public void TheCli_KeepsTheServerManagedFields_WhenItReplacesAnAccount()
    {
        foreach (var field in new[] { "Owner", "OrganizationId", "AdminDisabled", "AdminDisabledBy", "AdminDisabledUtc" })
            CollectionAssert.Contains(AccountConfigJson.KeptOnReplace.ToList(), field);

        // The provider record link is kept only when the new settings match the record
        // (AccountConfigJson.WhyProviderLinkIsDropped).
        CollectionAssert.DoesNotContain(AccountConfigJson.KeptOnReplace.ToList(), "ProviderId");
        CollectionAssert.DoesNotContain(AccountConfigJson.KeptOnReplace.ToList(), "providerId");
    }

    [TestMethod]
    public void TheConfigBinder_ReadsTheAdminDisable_ButNotTheRuntimeFlags()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Accounts:0:Id"] = "acc",
                ["Accounts:0:DisplayName"] = "A",
                ["Accounts:0:Provider"] = "ics",
                ["Accounts:0:AdminDisabled"] = "true",
                ["Accounts:0:OwnerDisabled"] = "true",
                ["Accounts:0:ProviderUnavailable"] = "true"
            })
            .Build();

        var account = config.Get<AdjutantConfiguration>()!.Accounts.Single();

        Assert.IsTrue(account.AdminDisabled);
        Assert.IsFalse(account.OwnerDisabled, "runtime state never comes from the file");
        Assert.IsFalse(account.ProviderUnavailable);
    }
}
