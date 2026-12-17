using System.Text.Json.Nodes;
using Adjutant.Auth;
using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Adjutant.Tests.Auth;

/// <summary>
/// The configuration binder reads names case-insensitively, so a hand-edited file may use
/// camelCase ("adjutant", "accounts", "enabled", "providerId"). Writes must change that
/// property, not add a second spelling: duplicate keys stop the file from loading.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ConfigFileCasingTests
{
    private static readonly PasswordProtector Protector = new(DataProtectionProvider.Create("AdjutantTests"));

    private string _tempDir = "";
    private string? _originalEnv;

    [TestInitialize]
    public void Setup()
    {
        _originalEnv = Environment.GetEnvironmentVariable(ConfigurationPaths.ConfigEnvVariable);
        _tempDir = Path.Combine(Path.GetTempPath(), "adjutant-casing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        Environment.SetEnvironmentVariable(ConfigurationPaths.ConfigEnvVariable, _tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Environment.SetEnvironmentVariable(ConfigurationPaths.ConfigEnvVariable, _originalEnv);
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private string ConfigPath => Path.Combine(_tempDir, "appsettings.json");

    private static AccountConfigurationService CreateService() =>
        new(NullLogger<AccountConfigurationService>.Instance, passwordProtector: Protector);

    /// <summary>Loads the file the way the server does; throws on duplicate keys.</summary>
    private IConfigurationRoot LoadAsServerDoes() =>
        new ConfigurationBuilder().AddJsonFile(ConfigPath, optional: false).Build();

    private static int CountKeys(JsonObject obj, string name) =>
        obj.Count(kv => string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase));

    private JsonObject ReadRoot() => JsonNode.Parse(File.ReadAllText(ConfigPath))!.AsObject();

    [TestMethod]
    public async Task TogglingACamelCaseRecord_ChangesItsOwnEnabledKey()
    {
        File.WriteAllText(ConfigPath, """
            { "adjutant": { "accounts": [],
              "providers": [ { "id": "mail", "displayName": "Mail", "type": "imap", "enabled": true } ] } }
            """);
        var service = CreateService();

        Assert.IsTrue(await service.SetProviderEnabledAsync("mail", false));
        Assert.IsFalse(await service.SetProviderEnabledAsync("mail", false), "already disabled: nothing to do");

        var record = ReadRoot()["adjutant"]!["providers"]![0]!.AsObject();
        Assert.AreEqual(1, CountKeys(record, "Enabled"));
        Assert.IsFalse((await service.GetProviderAsync("mail"))!.Enabled);
        LoadAsServerDoes();
    }

    [TestMethod]
    public async Task TheUpgrade_MovesAccountsOfACamelCaseFile_AndWritesOneProviderIdKey()
    {
        File.WriteAllText(ConfigPath, """
            { "adjutant": { "accounts": [
              { "id": "work", "displayName": "Work", "provider": "microsoft365", "providerId": "",
                "providerConfig": { "tenantId": "t1", "clientId": "c1" } } ] } }
            """);

        var result = await CreateService().MigrateInlineProvidersAsync();

        Assert.AreEqual(1, result.AccountsLinked);
        var root = ReadRoot();
        Assert.AreEqual(1, CountKeys(root, "Adjutant"));
        var adjutant = root["adjutant"]!.AsObject();
        Assert.AreEqual(1, CountKeys(adjutant, "Accounts"), "no second, empty Accounts array");
        Assert.AreEqual(1, CountKeys(adjutant, "Providers"));
        var account = adjutant["accounts"]![0]!.AsObject();
        Assert.AreEqual(1, CountKeys(account, "ProviderId"));
        Assert.AreEqual("microsoft365", account["ProviderId"]!.GetValue<string>());

        var loaded = LoadAsServerDoes();
        Assert.AreEqual("microsoft365", loaded["Adjutant:Accounts:0:ProviderId"]);
    }

    [TestMethod]
    public async Task AddingAnAccountToACamelCaseFile_UsesItsAccountsArray()
    {
        File.WriteAllText(ConfigPath, """
            { "adjutant": { "accounts": [
              { "id": "existing", "displayName": "E", "provider": "ics", "providerConfig": { "icsUrl": "https://a.example.com/c.ics" } } ] } }
            """);
        var service = CreateService();

        await service.AddAccountAsync(new AccountInfo
        {
            Id = "added",
            DisplayName = "A",
            Provider = "ics",
            ProviderConfig = new() { ["icsUrl"] = "https://b.example.com/c.ics" }
        });

        var accounts = await service.GetAllAccountsFromConfigAsync();
        CollectionAssert.AreEquivalent(new[] { "existing", "added" }, accounts.Select(a => a.Id).ToArray());
        LoadAsServerDoes();
    }
}
