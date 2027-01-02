using System.Text.Json;
using Adjutant.Auth;
using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Services;
using Adjutant.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Identity.Client.Extensions.Msal;
using Rocks;

namespace Adjutant.Tests.Auth;

/// <summary>
/// Persistence of the per-account Permissions block. Backward compatibility is the point:
/// configs written before permissions existed must keep every capability they had.
/// </summary>
[TestClass]
[DoNotParallelize]
public class AccountConfigurationServiceTests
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

    private static AccountConfigurationService CreateService() =>
        new(NullLogger<AccountConfigurationService>.Instance);

    private string ConfigPath => Path.Combine(_tempDir, "appsettings.json");

    private void WriteConfig(string accountsJson) =>
        File.WriteAllText(ConfigPath, $$"""
            {
              "Adjutant": {
                "Accounts": {{accountsJson}}
              }
            }
            """);

    [TestMethod]
    public async Task HandWrittenValues_AreReadAsTheServerReadsThem()
    {
        WriteConfig("""
            [{ "id": "mail", "displayName": "Mail", "provider": "imap", "enabled": "false", "priority": "3",
               "domains": ["example.com"], "permissions": { "emailSend": "false" },
               "providerConfig": { "imapPort": 993, "useSsl": true } },
             { "id": "no-provider", "displayName": "Incomplete" }]
            """);

        var account = (await CreateService().GetAllAccountsFromConfigAsync()).Single();

        Assert.IsFalse(account.Enabled);
        Assert.AreEqual(3, account.Priority);
        CollectionAssert.AreEqual(new[] { "example.com" }, account.Domains);
        Assert.IsFalse(account.Permissions.EmailSend);
        Assert.IsTrue(account.Permissions.EmailRead);
        Assert.AreEqual("993", account.ProviderConfig["imapPort"]);
        Assert.AreEqual("true", account.ProviderConfig["useSsl"], ignoreCase: true);
    }

    [TestMethod]
    public async Task AddAccount_PersistsPermissions_AndReadsThemBack()
    {
        var service = CreateService();
        var permissions = AccountPermissions.All
            .With(AccountPermission.EmailSend, false)
            .With(AccountPermission.CalendarWrite, false);

        await service.AddAccountAsync(TestData.CreateAccount(id: "acc-1", permissions: permissions));

        var stored = await service.GetAccountFromConfigAsync("acc-1");

        Assert.IsNotNull(stored);
        Assert.IsTrue(stored.Permissions.EmailRead);
        Assert.IsFalse(stored.Permissions.EmailSend);
        Assert.IsTrue(stored.Permissions.CalendarRead);
        Assert.IsFalse(stored.Permissions.CalendarWrite);
        Assert.IsTrue(stored.Permissions.ContactsRead);
        Assert.IsTrue(stored.Permissions.ContactsWrite);
    }

    [TestMethod]
    public async Task AddAccount_WritesPermissionsAsCamelCaseJson()
    {
        var service = CreateService();
        await service.AddAccountAsync(TestData.CreateAccount(
            id: "acc-1",
            permissions: AccountPermissions.None.With(AccountPermission.EmailRead, true)));

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(ConfigPath));
        var written = doc.RootElement
            .GetProperty("Adjutant").GetProperty("Accounts")[0]
            .GetProperty("Permissions");

        Assert.IsTrue(written.GetProperty("emailRead").GetBoolean());
        Assert.IsFalse(written.GetProperty("emailSend").GetBoolean());
        Assert.IsFalse(written.GetProperty("contactsWrite").GetBoolean());
    }

    [TestMethod]
    public async Task UpdatingAnAccountPreservesItsStoredOwnerAndOrganization()
    {
        var service = CreateService();
        await service.AddAccountAsync(TestData.CreateAccount(id: "owned", owner: "owner@example.com", organizationId: "organization"));
        await service.UpdateAccountAsync(TestData.CreateAccount(id: "owned", displayName: "Updated"));

        var stored = await service.GetAccountFromConfigAsync("owned");
        Assert.IsNotNull(stored);
        Assert.AreEqual("owner@example.com", stored.Owner);
        Assert.AreEqual("organization", stored.OrganizationId);
        Assert.AreEqual("Updated", stored.DisplayName);
    }

    [TestMethod]
    [DataRow("owned")]
    [DataRow("jane.work")]
    public async Task OwnedAccountsRejectLeftoverCredentialsAndClearTheirFilesOnRemoval(string accountId)
    {
        var service = CreateService();
        var account = TestData.CreateAccount(id: accountId, owner: "owner@example.com");
        var cache = ConfigurationPaths.GetMsalCachePath(account.Id);
        var google = ConfigurationPaths.GetGoogleCredentialsDirectory(account.Id);
        Assert.AreEqual(Path.Combine(_tempDir, "google", accountId), google, "Google credentials follow ADJUTANT_CONFIG.");

        await File.WriteAllTextAsync(cache, "stale");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.AddAccountAsync(account));
        File.Delete(cache);
        await service.AddAccountAsync(account);

        await File.WriteAllTextAsync(cache, "current");
        Directory.CreateDirectory(google);
        await service.RemoveAccountAsync(account.Id);

        Assert.IsFalse(File.Exists(cache));
        Assert.IsFalse(Directory.Exists(google));
        Assert.IsNull(await service.GetAccountFromConfigAsync(account.Id));
    }

    [TestMethod]
    public async Task ClearingMicrosoftCredentialsAlsoDropsTheTokensHeldInMemory()
    {
        var authExp = new IM365AuthenticationServiceCreateExpectations();
        authExp.Setups.ForgetAccount("work");
        var service = new AccountConfigurationService(NullLogger<AccountConfigurationService>.Instance, authExp.Instance());
        var cache = ConfigurationPaths.GetMsalCachePath("work");
        await File.WriteAllTextAsync(cache, "tokens");

        await service.ClearCredentialsAsync("work", "microsoft365");

        Assert.IsFalse(File.Exists(cache));
        authExp.Verify();
    }

    [TestMethod]
    public async Task RemovingAnOwnedAccountAlsoDropsTheTokensHeldInMemory()
    {
        var authExp = new IM365AuthenticationServiceCreateExpectations();
        authExp.Setups.ForgetAccount("owned");
        var service = new AccountConfigurationService(NullLogger<AccountConfigurationService>.Instance, authExp.Instance());
        await service.AddAccountAsync(TestData.CreateAccount(id: "owned", owner: "owner@example.com"));

        await service.RemoveAccountAsync("owned");

        authExp.Verify();
    }

    [TestMethod]
    public async Task RemovingAnOwnedAccountSucceedsWhenItsCredentialsCannotBeDeleted()
    {
        var service = CreateService();
        await service.AddAccountAsync(TestData.CreateAccount(id: "owned", owner: "owner@example.com"));
        // A directory where the token cache file should be cannot be deleted as a file.
        var cache = ConfigurationPaths.GetMsalCachePath("owned");
        Directory.CreateDirectory(cache);

        await service.RemoveAccountAsync("owned");

        Assert.IsNull(await service.GetAccountFromConfigAsync("owned"));
        // The leftover still blocks another owner from taking the ID.
        Assert.IsTrue(Directory.Exists(cache));
    }

    [TestMethod]
    public async Task ClearingAndRemovingStopSignInsAndTheInMemoryClientBeforeDeletingTokens()
    {
        var steps = new List<string>();
        var cache = ConfigurationPaths.GetMsalCachePath("owned");
        var authExp = new IM365AuthenticationServiceCreateExpectations();
        authExp.Setups.ForgetAccount("work").Callback(_ => steps.Add($"forget, cache present: {File.Exists(ConfigurationPaths.GetMsalCachePath("work"))}"));
        authExp.Setups.ForgetAccount("owned").Callback(_ => steps.Add($"forget, cache present: {File.Exists(cache)}"));
        var canceller = new RecordingCanceller(id => steps.Add($"cancel {id}, cache present: {File.Exists(ConfigurationPaths.GetMsalCachePath(id))}"));
        var service = new AccountConfigurationService(
            NullLogger<AccountConfigurationService>.Instance, authExp.Instance(), [canceller]);

        await File.WriteAllTextAsync(ConfigurationPaths.GetMsalCachePath("work"), "tokens");
        await service.ClearCredentialsAsync("work", "microsoft365");

        await service.AddAccountAsync(TestData.CreateAccount(id: "owned", owner: "owner@example.com"));
        await File.WriteAllTextAsync(cache, "tokens");
        await service.RemoveAccountAsync("owned");

        CollectionAssert.AreEqual(new[]
        {
            "cancel work, cache present: True",
            "forget, cache present: True",
            "cancel owned, cache present: True",
            "forget, cache present: True"
        }, steps);
        Assert.IsFalse(File.Exists(ConfigurationPaths.GetMsalCachePath("work")));
        Assert.IsFalse(File.Exists(cache));
        authExp.Verify();
    }

    private sealed class RecordingCanceller(Action<string> onCancel) : IPendingSignInCanceller
    {
        public void CancelPendingSignIns(string accountId) => onCancel(accountId);
    }

    [TestMethod]
    public void MicrosoftTokensInThePlatformStoreCountAsCredentialsAndAreDeleted()
    {
        // Detection and deletion go through MSAL's own storage. Tests use its plain-file backend
        // (see TestAssemblySetup), so this never touches the macOS Keychain.
        var accountId = "platform-" + Guid.NewGuid().ToString("N");
        var storage = Storage.Create(M365TokenCacheStorage.CreateProperties(accountId));
        Assert.IsFalse(ConfigurationPaths.HasAccountCredentials(accountId));

        storage.WriteData("{}"u8.ToArray());
        try
        {
            Assert.IsTrue(ConfigurationPaths.HasAccountCredentials(accountId));

            ConfigurationPaths.DeleteAccountCredentialFiles(accountId);

            Assert.IsFalse(ConfigurationPaths.HasAccountCredentials(accountId));
            Assert.AreEqual(0, storage.ReadData().Length);
        }
        finally
        {
            storage.Clear(ignoreExceptions: true);
        }
    }

    [TestMethod]
    public async Task GetAccount_ConfigWithNoPermissionsBlock_GrantsEverything()
    {
        // A config written before this feature existed.
        WriteConfig("""
            [
              {
                "Id": "legacy",
                "DisplayName": "Legacy",
                "Provider": "microsoft365",
                "Enabled": true,
                "Priority": 0,
                "Domains": [],
                "ProviderConfig": { "TenantId": "t", "ClientId": "c" }
              }
            ]
            """);

        var stored = await CreateService().GetAccountFromConfigAsync("legacy");

        Assert.IsNotNull(stored);
        Assert.IsNull(stored.Owner);
        Assert.AreEqual(AccountInfo.DefaultOrganizationId, stored.OrganizationId);
        foreach (var permission in AccountPermissions.AllPermissions)
            Assert.IsTrue(stored.Permissions.IsGranted(permission), permission.ToString());
    }

    [TestMethod]
    public async Task GetAccount_PartialPermissionsBlock_DefaultsOmittedFlagsToGranted()
    {
        WriteConfig("""
            [
              {
                "Id": "partial",
                "DisplayName": "Partial",
                "Provider": "google",
                "Permissions": { "emailSend": false },
                "ProviderConfig": {}
              }
            ]
            """);

        var stored = await CreateService().GetAccountFromConfigAsync("partial");

        Assert.IsNotNull(stored);
        Assert.IsFalse(stored.Permissions.EmailSend);
        Assert.IsTrue(stored.Permissions.EmailRead);
        Assert.IsTrue(stored.Permissions.CalendarWrite);
    }

    [TestMethod]
    public async Task GetAccount_PascalCasePermissionsBlock_IsHonoured()
    {
        WriteConfig("""
            [
              {
                "Id": "pascal",
                "DisplayName": "Pascal",
                "Provider": "google",
                "Permissions": { "EmailRead": false, "CalendarRead": false },
                "ProviderConfig": {}
              }
            ]
            """);

        var stored = await CreateService().GetAccountFromConfigAsync("pascal");

        Assert.IsNotNull(stored);
        Assert.IsFalse(stored.Permissions.EmailRead);
        Assert.IsFalse(stored.Permissions.CalendarRead);
        Assert.IsTrue(stored.Permissions.ContactsRead);
    }

    [TestMethod]
    public async Task UpdateAccount_ReplacesPermissions()
    {
        var service = CreateService();
        await service.AddAccountAsync(TestData.CreateAccount(id: "acc-1"));

        var existing = await service.GetAccountFromConfigAsync("acc-1");
        Assert.IsNotNull(existing);

        await service.UpdateAccountAsync(new AccountInfo
        {
            Id = existing.Id,
            DisplayName = existing.DisplayName,
            Provider = existing.Provider,
            Domains = existing.Domains,
            Enabled = existing.Enabled,
            Priority = existing.Priority,
            Permissions = AccountPermissions.None.With(AccountPermission.CalendarRead, true),
            ProviderConfig = existing.ProviderConfig
        });

        var updated = await service.GetAccountFromConfigAsync("acc-1");

        Assert.IsNotNull(updated);
        Assert.IsTrue(updated.Permissions.CalendarRead);
        Assert.IsFalse(updated.Permissions.EmailRead);
        Assert.IsFalse(updated.Permissions.ContactsWrite);
    }

    [TestMethod]
    public async Task AddAccount_MultipleAccountsSameProvider_KeepIndependentPermissions()
    {
        var service = CreateService();

        await service.AddAccountAsync(TestData.CreateAccount(
            id: "gmail-work", provider: "google",
            permissions: AccountPermissions.None.With(AccountPermission.EmailRead, true)));
        await service.AddAccountAsync(TestData.CreateAccount(
            id: "gmail-personal", provider: "google"));

        var work = await service.GetAccountFromConfigAsync("gmail-work");
        var personal = await service.GetAccountFromConfigAsync("gmail-personal");

        Assert.IsNotNull(work);
        Assert.IsNotNull(personal);
        Assert.IsFalse(work.Permissions.EmailSend);
        Assert.IsTrue(personal.Permissions.EmailSend);
    }
}
