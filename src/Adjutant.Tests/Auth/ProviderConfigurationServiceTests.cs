using System.Text.Json.Nodes;
using Adjutant.Auth;
using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Adjutant.Tests.Auth;

/// <summary>
/// Provider records in the config file: CRUD, the account link checks (AllowedHosts), and the
/// one-time upgrade that creates records for existing OAuth accounts.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ProviderConfigurationServiceTests
{
    private static readonly PasswordProtector Protector = new(DataProtectionProvider.Create("AdjutantTests"));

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
            if (File.Exists(ConfigPath))
                File.SetAttributes(ConfigPath, FileAttributes.Normal);
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory isn't worth failing a test over.
        }
    }

    private string ConfigPath => Path.Combine(_tempDir, "appsettings.json");

    private static AccountConfigurationService CreateService() =>
        new(NullLogger<AccountConfigurationService>.Instance, passwordProtector: Protector);

    private void WriteConfig(string accountsJson, string providersJson = "[]") =>
        File.WriteAllText(ConfigPath, $$"""
            {
              "Adjutant": {
                "Accounts": {{accountsJson}},
                "Providers": {{providersJson}}
              }
            }
            """);

    private JsonObject ReadRoot() => JsonNode.Parse(File.ReadAllText(ConfigPath))!.AsObject();

    private static ProviderDefinition ImapRecord(List<string>? allowedHosts = null, bool enabled = true) => new()
    {
        Id = "mail",
        DisplayName = "Company mail",
        Type = "imap",
        Enabled = enabled,
        AllowedHosts = allowedHosts ?? ["mail.example.com", "*.example.org"]
    };

    private static AccountInfo ImapAccount(string host, string id = "alice-mail", string? providerId = "mail") => new()
    {
        Id = id,
        DisplayName = "Alice",
        Provider = "imap",
        ProviderId = providerId,
        ProviderConfig = new()
        {
            ["imapHost"] = host, ["smtpHost"] = host, ["username"] = "alice", ["password"] = "pw"
        }
    };

    // ── CRUD ─────────────────────────────────────────────────────────

    [TestMethod]
    public async Task AddProvider_EncryptsTheClientSecret_AndReadsTheRecordBack()
    {
        var service = CreateService();
        await service.AddProviderAsync(new ProviderDefinition
        {
            Id = "family-google", DisplayName = "Family Google", Type = "gmail",
            Settings = new() { ["clientId"] = "client-1", ["empty"] = " " },
            ClientSecret = "secret-1"
        });

        var stored = await service.GetProviderAsync("family-google");

        Assert.IsNotNull(stored);
        Assert.AreEqual("google", stored.Type, "The type is stored in its canonical form.");
        Assert.AreEqual("client-1", stored.Settings["clientId"]);
        Assert.IsFalse(stored.Settings.ContainsKey("empty"));
        Assert.IsTrue(PasswordProtector.IsProtected(stored.ClientSecret));
        Assert.AreEqual("secret-1", Protector.Unprotect(stored.ClientSecret!));
        Assert.IsFalse(File.ReadAllText(ConfigPath).Contains("secret-1"), "The plain secret never reaches the file.");
    }

    [TestMethod]
    public async Task AddProvider_RejectsInvalidRecordsAndDuplicates()
    {
        var service = CreateService();

        await Assert.ThrowsExactlyAsync<ProviderValidationException>(() => service.AddProviderAsync(new ProviderDefinition
        {
            Id = "g", DisplayName = "G", Type = "google", Settings = new() { ["clientId"] = "c" }
        }), "A Google record needs a client secret.");
        await Assert.ThrowsExactlyAsync<ProviderValidationException>(() => service.AddProviderAsync(
            ImapRecord(allowedHosts: ["*.com"])));

        await service.AddProviderAsync(ImapRecord());
        await Assert.ThrowsExactlyAsync<ProviderValidationException>(() => service.AddProviderAsync(ImapRecord()));
    }

    [TestMethod]
    public async Task UpdateProvider_KeepsTheSecretWhenNoneIsGiven_AndCannotChangeTheType()
    {
        var service = CreateService();
        await service.AddProviderAsync(new ProviderDefinition
        {
            Id = "g", DisplayName = "G", Type = "google", Settings = new() { ["clientId"] = "c" }, ClientSecret = "s1"
        });

        await service.UpdateProviderAsync(new ProviderDefinition
        {
            Id = "g", DisplayName = "Renamed", Type = "google", Settings = new() { ["clientId"] = "c2" }, ClientSecret = null
        });
        var stored = await service.GetProviderAsync("g");
        Assert.AreEqual("Renamed", stored!.DisplayName);
        Assert.AreEqual("c2", stored.Settings["clientId"]);
        Assert.AreEqual("s1", Protector.Unprotect(stored.ClientSecret!));

        await service.UpdateProviderAsync(new ProviderDefinition
        {
            Id = "g", DisplayName = "Renamed", Type = "google", Settings = new() { ["clientId"] = "c2" }, ClientSecret = "s2"
        });
        Assert.AreEqual("s2", Protector.Unprotect((await service.GetProviderAsync("g"))!.ClientSecret!));

        await Assert.ThrowsExactlyAsync<ProviderValidationException>(() => service.UpdateProviderAsync(new ProviderDefinition
        {
            Id = "g", DisplayName = "G", Type = "microsoft365", Settings = new() { ["clientId"] = "c", ["tenantId"] = "t" }
        }));
    }

    [TestMethod]
    public async Task RemoveProvider_IsRefusedWhileAnAccountUsesIt()
    {
        var service = CreateService();
        await service.AddProviderAsync(ImapRecord());
        await service.AddAccountAsync(ImapAccount("mail.example.com"));

        var error = await Assert.ThrowsExactlyAsync<ProviderValidationException>(() => service.RemoveProviderAsync("mail"));
        StringAssert.Contains(error.Message, "alice-mail");
        CollectionAssert.AreEqual(new[] { "alice-mail" }, (await service.GetReferencingAccountIdsAsync("mail")).ToArray());

        await service.RemoveAccountAsync("alice-mail");
        await service.RemoveProviderAsync("mail");
        Assert.IsNull(await service.GetProviderAsync("mail"));
    }

    [TestMethod]
    public async Task SetProviderEnabled_TogglesTheRecord()
    {
        var service = CreateService();
        await service.AddProviderAsync(ImapRecord());

        await service.SetProviderEnabledAsync("mail", false);
        Assert.IsFalse((await service.GetProviderAsync("mail"))!.Enabled);

        await service.SetProviderEnabledAsync("mail", true);
        Assert.IsTrue((await service.GetProviderAsync("mail"))!.Enabled);
    }

    // ── Account links ────────────────────────────────────────────────

    [TestMethod]
    [DataRow("mail.example.com")]
    [DataRow("imap.eu.example.org")]
    public async Task AccountWithAnAllowedHost_IsSaved(string host)
    {
        var service = CreateService();
        await service.AddProviderAsync(ImapRecord());

        await service.AddAccountAsync(ImapAccount(host));

        var stored = await service.GetAccountFromConfigAsync("alice-mail");
        Assert.AreEqual("mail", stored!.ProviderId);
    }

    [TestMethod]
    [DataRow("evil.example.net")]
    [DataRow("169.254.169.254")]
    [DataRow("example.org")]
    public async Task AccountWithADisallowedHost_IsRefusedOnAddAndUpdate(string host)
    {
        var service = CreateService();
        await service.AddProviderAsync(ImapRecord());

        await Assert.ThrowsExactlyAsync<ProviderValidationException>(() => service.AddAccountAsync(ImapAccount(host)));

        await service.AddAccountAsync(ImapAccount("mail.example.com"));
        await Assert.ThrowsExactlyAsync<ProviderValidationException>(() => service.UpdateAccountAsync(ImapAccount(host)));
        Assert.AreEqual("mail.example.com", (await service.GetAccountFromConfigAsync("alice-mail"))!.ProviderConfig["imapHost"]);
    }

    [TestMethod]
    public async Task AccountLink_RequiresAnExistingEnabledRecordOfTheSameType()
    {
        var service = CreateService();
        await service.AddProviderAsync(ImapRecord(enabled: false));

        await Assert.ThrowsExactlyAsync<ProviderValidationException>(
            () => service.AddAccountAsync(ImapAccount("mail.example.com", providerId: "missing")));
        await Assert.ThrowsExactlyAsync<ProviderValidationException>(
            () => service.AddAccountAsync(ImapAccount("mail.example.com")), "A disabled record takes no new accounts.");
        await Assert.ThrowsExactlyAsync<ProviderValidationException>(() => service.AddAccountAsync(new AccountInfo
        {
            Id = "ics", DisplayName = "ICS", Provider = "ics", ProviderId = "mail",
            ProviderConfig = new() { ["icsUrl"] = "https://mail.example.com/a.ics" }
        }));
    }

    [TestMethod]
    public async Task AccountOfADisabledRecord_CanStillBeEdited()
    {
        var service = CreateService();
        await service.AddProviderAsync(ImapRecord());
        await service.AddAccountAsync(ImapAccount("mail.example.com"));
        await service.SetProviderEnabledAsync("mail", false);

        var renamed = ImapAccount("mail.example.com");
        await service.UpdateAccountAsync(new AccountInfo
        {
            Id = renamed.Id, DisplayName = "Renamed", Provider = renamed.Provider,
            ProviderId = renamed.ProviderId, ProviderConfig = renamed.ProviderConfig
        });

        Assert.AreEqual("Renamed", (await service.GetAccountFromConfigAsync("alice-mail"))!.DisplayName);
    }

    // ── Upgrade ──────────────────────────────────────────────────────

    private const string OAuthAccounts = """
        [
          { "Id": "work-1", "DisplayName": "W1", "Provider": "microsoft365",
            "ProviderConfig": { "TenantId": "contoso", "ClientId": "app-1" } },
          { "Id": "work-2", "DisplayName": "W2", "Provider": "m365",
            "ProviderConfig": { "tenantId": "CONTOSO", "clientId": "APP-1", "scopes": "Mail.Read" } },
          { "Id": "other-tenant", "DisplayName": "O", "Provider": "microsoft365",
            "ProviderConfig": { "TenantId": "fabrikam", "ClientId": "app-1" } },
          { "Id": "personal", "DisplayName": "P", "Provider": "outlook.com",
            "ProviderConfig": { "tenantId": "consumers", "clientId": "app-2" } },
          { "Id": "gmail-1", "DisplayName": "G1", "Provider": "google",
            "ProviderConfig": { "ClientId": "g-client", "ClientSecret": "g-secret" } },
          { "Id": "gmail-2", "DisplayName": "G2", "Provider": "gmail",
            "ProviderConfig": { "clientId": "g-client", "clientSecret": "g-secret" } },
          { "Id": "imap", "DisplayName": "I", "Provider": "imap",
            "ProviderConfig": { "imapHost": "mail.example.com", "username": "u", "password": "p" } },
          { "Id": "feed", "DisplayName": "F", "Provider": "ics",
            "ProviderConfig": { "icsUrl": "https://example.com/a.ics" } }
        ]
        """;

    [TestMethod]
    public async Task Upgrade_CreatesOneRecordPerAppRegistration_AndLinksTheAccounts()
    {
        WriteConfig(OAuthAccounts);
        var service = CreateService();

        var result = await service.MigrateInlineProvidersAsync();

        Assert.AreEqual(4, result.ProvidersCreated, "contoso/app-1, fabrikam/app-1, consumers/app-2, g-client.");
        Assert.AreEqual(6, result.AccountsLinked);
        Assert.IsFalse(result.SkippedReadOnly);

        var accounts = (await service.GetAllAccountsFromConfigAsync()).ToDictionary(a => a.Id);
        Assert.AreEqual(accounts["work-1"].ProviderId, accounts["work-2"].ProviderId);
        Assert.AreNotEqual(accounts["work-1"].ProviderId, accounts["other-tenant"].ProviderId);
        Assert.AreEqual(accounts["gmail-1"].ProviderId, accounts["gmail-2"].ProviderId);
        Assert.IsNull(accounts["imap"].ProviderId, "Credential-only accounts are not moved.");
        Assert.IsNull(accounts["feed"].ProviderId);

        // Inline keys stay for a downgrade.
        Assert.AreEqual("app-1", accounts["work-1"].ProviderConfig["ClientId"]);
        Assert.AreEqual("g-secret", accounts["gmail-1"].ProviderConfig["clientSecret"]);

        var google = await service.GetProviderAsync(accounts["gmail-1"].ProviderId!);
        Assert.AreEqual("google", google!.Type);
        Assert.AreEqual("g-client", google.Settings["clientId"]);
        Assert.AreEqual("g-secret", Protector.Unprotect(google.ClientSecret!));

        var work = await service.GetProviderAsync(accounts["work-1"].ProviderId!);
        Assert.AreEqual("contoso", work!.Settings["tenantId"]);
        Assert.IsFalse(work.Settings.ContainsKey("scopes"), "Scopes stay on the account that has them.");
    }

    [TestMethod]
    public async Task Upgrade_WritesABackupOfTheOriginalFile()
    {
        WriteConfig(OAuthAccounts);
        var original = File.ReadAllText(ConfigPath);

        var result = await CreateService().MigrateInlineProvidersAsync();

        Assert.IsNotNull(result.BackupPath);
        StringAssert.StartsWith(Path.GetFileName(result.BackupPath), "appsettings.json.bak-");
        Assert.AreEqual(_tempDir, Path.GetDirectoryName(result.BackupPath));
        Assert.AreEqual(original, File.ReadAllText(result.BackupPath));
    }

    [TestMethod]
    public async Task Upgrade_IsIdempotent()
    {
        WriteConfig(OAuthAccounts);
        var service = CreateService();
        await service.MigrateInlineProvidersAsync();
        var afterFirst = File.ReadAllText(ConfigPath);

        var second = await service.MigrateInlineProvidersAsync();

        Assert.AreEqual(ProviderMigrationResult.NothingToDo, second);
        Assert.AreEqual(afterFirst, File.ReadAllText(ConfigPath));
        Assert.AreEqual(1, Directory.GetFiles(_tempDir, "appsettings.json.bak-*").Length, "No second backup.");
    }

    [TestMethod]
    public async Task Upgrade_RunsOnce_AndDoesNotLinkAnAccountAddedLater()
    {
        WriteConfig(OAuthAccounts);
        var service = CreateService();
        await service.MigrateInlineProvidersAsync();
        Assert.IsTrue(ReadRoot()["Adjutant"]![ConfigurationPaths.ProviderRecordsMigratedKey]!.GetValue<bool>());

        // An older CLI adds another inline account with the same app registration. The upgrade
        // is done, so it must not change the administrator's choices: the account stays inline.
        var root = ReadRoot();
        root["Adjutant"]!["Accounts"]!.AsArray().Add(JsonNode.Parse("""
            { "Id": "gmail-3", "DisplayName": "G3", "Provider": "google",
              "ProviderConfig": { "clientId": "g-client", "clientSecret": "g-secret" } }
            """));
        File.WriteAllText(ConfigPath, root.ToJsonString());
        var before = File.ReadAllText(ConfigPath);

        var result = await service.MigrateInlineProvidersAsync();

        Assert.AreEqual(ProviderMigrationResult.NothingToDo, result);
        Assert.IsNull((await service.GetAccountFromConfigAsync("gmail-3"))!.ProviderId);
        Assert.AreEqual(before, File.ReadAllText(ConfigPath));
    }

    [TestMethod]
    public async Task Upgrade_DoesNotRelinkAnAccountThatTheAdministratorUnlinked()
    {
        WriteConfig(OAuthAccounts);
        var service = CreateService();
        await service.MigrateInlineProvidersAsync();

        var root = ReadRoot();
        var gmail = root["Adjutant"]!["Accounts"]!.AsArray()
            .Single(a => a!["Id"]!.GetValue<string>() == "gmail-1")!.AsObject();
        gmail.Remove("ProviderId");
        File.WriteAllText(ConfigPath, root.ToJsonString());

        await CreateService().MigrateInlineProvidersAsync();

        Assert.IsNull((await service.GetAccountFromConfigAsync("gmail-1"))!.ProviderId);
    }

    [TestMethod]
    public async Task Upgrade_GroupsGoogleAccountsByTheirSecretToo()
    {
        WriteConfig("""
            [
              { "Id": "a", "DisplayName": "A", "Provider": "google",
                "ProviderConfig": { "clientId": "g", "clientSecret": "old" } },
              { "Id": "b", "DisplayName": "B", "Provider": "google",
                "ProviderConfig": { "clientId": "g", "clientSecret": "new" } }
            ]
            """);

        var result = await CreateService().MigrateInlineProvidersAsync();

        Assert.AreEqual(2, result.ProvidersCreated, "No account gets a different secret than it has today.");
    }

    [TestMethod]
    public async Task Upgrade_SkipsAReadOnlyFile_WithoutChangingIt()
    {
        WriteConfig(OAuthAccounts);
        var original = File.ReadAllText(ConfigPath);
        File.SetAttributes(ConfigPath, FileAttributes.ReadOnly);

        var result = await CreateService().MigrateInlineProvidersAsync();

        Assert.IsTrue(result.SkippedReadOnly);
        Assert.AreEqual(0, result.ProvidersCreated);
        Assert.AreEqual(original, File.ReadAllText(ConfigPath));
        Assert.AreEqual(0, Directory.GetFiles(_tempDir, "appsettings.json.bak-*").Length);
    }

    [TestMethod]
    public async Task Upgrade_WithNothingToMove_WritesOnlyTheMarker_AndNoBackup()
    {
        WriteConfig("""
            [ { "Id": "imap", "DisplayName": "I", "Provider": "imap",
                "ProviderConfig": { "imapHost": "mail.example.com", "username": "u", "password": "p" } } ]
            """);
        var accountsBefore = ReadRoot()["Adjutant"]!["Accounts"]!.ToJsonString();

        var result = await CreateService().MigrateInlineProvidersAsync();

        Assert.AreEqual(ProviderMigrationResult.NothingToDo, result);
        var root = ReadRoot();
        Assert.IsTrue(root["Adjutant"]![ConfigurationPaths.ProviderRecordsMigratedKey]!.GetValue<bool>());
        Assert.AreEqual(accountsBefore, root["Adjutant"]!["Accounts"]!.ToJsonString());
        Assert.AreEqual(0, Directory.GetFiles(_tempDir, "appsettings.json.bak-*").Length);
    }

    [TestMethod]
    public async Task Upgrade_WithNothingToMove_LeavesAReadOnlyFileAsItIs()
    {
        WriteConfig("""
            [ { "Id": "feed", "DisplayName": "F", "Provider": "ics",
                "ProviderConfig": { "icsUrl": "https://example.com/a.ics" } } ]
            """);
        var original = File.ReadAllText(ConfigPath);
        File.SetAttributes(ConfigPath, FileAttributes.ReadOnly);

        var result = await CreateService().MigrateInlineProvidersAsync();

        Assert.AreEqual(ProviderMigrationResult.NothingToDo, result);
        Assert.AreEqual(original, File.ReadAllText(ConfigPath));
        Assert.AreEqual(0, Directory.GetFiles(_tempDir, "appsettings.json.bak-*").Length);
    }

    [TestMethod]
    public async Task ANewConfigFile_HasTheMarker_SoTheUpgradeNeverRuns()
    {
        Assert.IsTrue(ConfigurationPaths.EnsureConfigFileExists());

        Assert.IsTrue(ReadRoot()["Adjutant"]![ConfigurationPaths.ProviderRecordsMigratedKey]!.GetValue<bool>());
        Assert.AreEqual(ProviderMigrationResult.NothingToDo, await CreateService().MigrateInlineProvidersAsync());
    }

    [TestMethod]
    public async Task Upgrade_SkipsAFileThatHasTheMarker()
    {
        // A new install writes the marker with its first config file, so it never runs the upgrade.
        WriteConfig(OAuthAccounts);
        var root = ReadRoot();
        root["Adjutant"]![ConfigurationPaths.ProviderRecordsMigratedKey] = true;
        File.WriteAllText(ConfigPath, root.ToJsonString());

        var result = await CreateService().MigrateInlineProvidersAsync();

        Assert.AreEqual(ProviderMigrationResult.NothingToDo, result);
        Assert.IsNull((await CreateService().GetAccountFromConfigAsync("work-1"))!.ProviderId);
    }
}
