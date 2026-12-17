using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Security;
using Adjutant.Tests.Helpers;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Adjutant.Tests.Providers;

/// <summary>
/// The registry loads each account merged with its provider record, so provider services read
/// one dictionary as before, and a change to a record reaches every account that uses it.
/// </summary>
[TestClass]
public class AccountRegistryProviderTests
{
    private static readonly PasswordProtector Protector = new(DataProtectionProvider.Create("AdjutantTests"));

    private static ProviderDefinition Google(string clientId = "client-1", string secret = "secret-1", bool enabled = true) => new()
    {
        Id = "family-google",
        DisplayName = "Family Google",
        Type = "google",
        Enabled = enabled,
        Settings = new() { ["clientId"] = clientId },
        ClientSecret = Protector.Protect(secret)
    };

    private static AccountInfo Linked(string id, string providerId = "family-google") => new()
    {
        Id = id,
        DisplayName = id,
        Provider = "google",
        ProviderId = providerId
    };

    private static (AccountRegistry Registry, TestOptionsMonitor<AdjutantConfiguration> Monitor) Create(
        IEnumerable<ProviderDefinition> providers, params AccountInfo[] accounts)
    {
        var monitor = new TestOptionsMonitor<AdjutantConfiguration>(new AdjutantConfiguration
        {
            Accounts = [.. accounts],
            Providers = [.. providers]
        });
        return (new AccountRegistry(monitor, NullLogger<AccountRegistry>.Instance, Protector), monitor);
    }

    [TestMethod]
    public async Task LinkedAccount_GetsTheRecordsSettingsAndTheDecryptedSecret()
    {
        var (registry, _) = Create([Google()], Linked("alice-gmail"));
        using var owned = registry;

        var account = await registry.GetAccountAsync("alice-gmail");

        Assert.IsNotNull(account);
        Assert.IsTrue(account.Enabled);
        Assert.AreEqual("client-1", account.ProviderConfig["clientId"]);
        Assert.AreEqual("secret-1", account.ProviderConfig["clientSecret"]);
        Assert.AreEqual("family-google", account.ProviderId);
    }

    [TestMethod]
    public async Task DisabledRecord_MakesEveryLinkedAccountInactive()
    {
        var (registry, _) = Create([Google(enabled: false)], Linked("alice-gmail"), Linked("bob-gmail"));
        using var owned = registry;

        foreach (var id in new[] { "alice-gmail", "bob-gmail" })
        {
            var account = await registry.GetAccountAsync(id);
            Assert.IsNotNull(account, "The console still lists the account.");
            Assert.IsFalse(account.Enabled);
            Assert.AreEqual(0, account.ProviderConfig.Count);
        }
        Assert.AreEqual(0, registry.GetEnabledAccounts().Count());
    }

    [TestMethod]
    public async Task MissingRecord_MakesTheAccountInactive()
    {
        var (registry, _) = Create([], Linked("alice-gmail", providerId: "gone"));
        using var owned = registry;

        var account = await registry.GetAccountAsync("alice-gmail");

        Assert.IsNotNull(account);
        Assert.IsFalse(account.Enabled);
    }

    [TestMethod]
    public async Task AccountWithoutRecord_KeepsItsInlineConfig()
    {
        var inline = TestData.CreateAccount(id: "legacy", provider: "google",
            providerConfig: new() { ["clientId"] = "inline", ["clientSecret"] = "plain" });
        var (registry, _) = Create([Google()], inline);
        using var owned = registry;

        var account = await registry.GetAccountAsync("legacy");

        Assert.AreSame(inline, account);
    }

    [TestMethod]
    public void ChangedClientId_DropsCachedStateOfEveryLinkedAccount()
    {
        var unrelated = TestData.CreateAccount(id: "work", providerConfig: new() { ["tenantId"] = "t", ["clientId"] = "c" });
        var (registry, monitor) = Create([Google()], Linked("alice-gmail"), Linked("bob-gmail"), unrelated);
        using var owned = registry;
        var changed = new List<string>();
        registry.AccountChanged += changed.Add;

        monitor.Set(new AdjutantConfiguration
        {
            Accounts = [Linked("alice-gmail"), Linked("bob-gmail"), unrelated],
            Providers = [Google(clientId: "client-2")]
        });

        CollectionAssert.AreEquivalent(new[] { "alice-gmail", "bob-gmail" }, changed);
    }

    [TestMethod]
    public void ChangedSecret_DropsCachedState_ButReEncryptingTheSameSecretDoesNot()
    {
        var (registry, monitor) = Create([Google()], Linked("alice-gmail"));
        using var owned = registry;
        var changed = new List<string>();
        registry.AccountChanged += changed.Add;

        // Protect() is not deterministic, so the stored value changes; the secret does not.
        monitor.Set(new AdjutantConfiguration { Accounts = [Linked("alice-gmail")], Providers = [Google()] });
        Assert.AreEqual(0, changed.Count);

        monitor.Set(new AdjutantConfiguration { Accounts = [Linked("alice-gmail")], Providers = [Google(secret: "rotated")] });
        CollectionAssert.AreEqual(new[] { "alice-gmail" }, changed);
    }

    [TestMethod]
    public void DisablingTheRecord_DropsCachedState()
    {
        var (registry, monitor) = Create([Google()], Linked("alice-gmail"));
        using var owned = registry;
        var changed = new List<string>();
        registry.AccountChanged += changed.Add;

        monitor.Set(new AdjutantConfiguration { Accounts = [Linked("alice-gmail")], Providers = [Google(enabled: false)] });

        CollectionAssert.AreEqual(new[] { "alice-gmail" }, changed);
    }

    [TestMethod]
    public void UpgradeToARecordWithTheSameSettings_KeepsCachedState()
    {
        var inline = new AccountInfo
        {
            Id = "alice-gmail", DisplayName = "alice-gmail", Provider = "google",
            ProviderConfig = new() { ["ClientId"] = "client-1", ["ClientSecret"] = "secret-1" }
        };
        var (registry, monitor) = Create([], inline);
        using var owned = registry;
        var changed = new List<string>();
        registry.AccountChanged += changed.Add;

        var migrated = new AccountInfo
        {
            Id = inline.Id, DisplayName = inline.DisplayName, Provider = inline.Provider,
            ProviderId = "family-google", ProviderConfig = inline.ProviderConfig
        };
        monitor.Set(new AdjutantConfiguration { Accounts = [migrated], Providers = [Google()] });

        Assert.AreEqual(0, changed.Count);
    }

    [TestMethod]
    public void ProviderRecords_BindFromTheConfigFile()
    {
        const string json = """
            {
              "Adjutant": {
                "Accounts": [ { "Id": "alice-mail", "DisplayName": "Alice", "Provider": "imap", "ProviderId": "mail",
                                "ProviderConfig": { "username": "alice", "password": "pw", "imapHost": "imap.example.com" } } ],
                "Providers": [ { "Id": "mail", "DisplayName": "Mail", "Type": "imap", "Enabled": true,
                                 "Settings": { "SmtpHost": "smtp.example.com", "imapPort": 993 },
                                 "AllowedHosts": [ "*.example.com" ] } ]
              }
            }
            """;
        var configuration = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)))
            .Build()
            .GetSection(AdjutantConfiguration.SectionName)
            .Get<AdjutantConfiguration>()!;

        var record = configuration.Providers.Single();
        Assert.AreEqual("993", record.Settings["IMAPPORT"], "Settings keys ignore case and numbers bind as text.");
        CollectionAssert.AreEqual(new[] { "*.example.com" }, record.AllowedHosts);

        var monitor = new TestOptionsMonitor<AdjutantConfiguration>(configuration);
        using var registry = new AccountRegistry(monitor, NullLogger<AccountRegistry>.Instance, Protector);
        var account = registry.GetEnabledAccounts().Single();
        Assert.AreEqual("smtp.example.com", account.ProviderConfig["smtpHost"]);
        Assert.AreEqual("imap.example.com", account.ProviderConfig["imapHost"]);
        Assert.AreEqual("993", account.ProviderConfig["imapPort"]);
    }
}
