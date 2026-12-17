using System.Text.Json;
using Adjutant.Core.Configuration;
using Adjutant.Core.Providers;
using Adjutant.Core.Security;
using Microsoft.AspNetCore.DataProtection;

namespace Adjutant.Tests.Configuration;

/// <summary>
/// The CLI reads the raw JSON file. These tests check that it merges provider records
/// (<c>Adjutant:Providers</c>) the way the server does and stops when a record cannot be used.
/// </summary>
[TestClass]
public class AccountConfigJsonProviderTests
{
    private static JsonElement Section(string json) => JsonDocument.Parse(json).RootElement;

    private static Dictionary<string, JsonElement> Account(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    private static EffectiveAccount Resolve(string section, string account, Func<string, string>? unprotect = null)
    {
        var adjutant = Section(section);
        return AccountConfigJson.ResolveAccount(
            AccountConfigJson.ReadAccount(Account(account)), AccountConfigJson.ReadProviders(adjutant), unprotect);
    }

    private const string M365Account = """
        { "Id": "work", "Provider": "microsoft365", "ProviderId": "contoso",
          "ProviderConfig": { "clientId": "inline-client", "tenantId": "inline-tenant" } }
        """;

    [TestMethod]
    public void ReadAccount_ReadsProviderId()
    {
        var account = AccountConfigJson.ReadAccount(Account("""{ "id": "a", "provider": "imap", "providerId": "mail" }"""));

        Assert.AreEqual("mail", account.ProviderId);
    }

    [TestMethod]
    public void ReadProviders_ReadsPascalAndCamelCaseEntries()
    {
        var providers = AccountConfigJson.ReadProviders(Section("""
            { "Providers": [
                { "Id": "contoso", "DisplayName": "Contoso", "Type": "microsoft365", "Enabled": true,
                  "Settings": { "clientId": "c1", "tenantId": "t1" } },
                { "id": "mail", "type": "imap", "enabled": "false", "organizationId": "org2",
                  "settings": { "imapHost": "imap.example.com", "imapPort": 993 },
                  "allowedHosts": [ "*.example.com" ], "clientSecret": "ENC:x" },
                { "Id": "", "Type": "google" },
                { "Id": "no-type" }
            ] }
            """));

        Assert.AreEqual(2, providers.Count);
        Assert.AreEqual("contoso", providers[0].Id);
        Assert.AreEqual("Contoso", providers[0].DisplayName);
        Assert.IsTrue(providers[0].Enabled);
        Assert.AreEqual("c1", providers[0].Settings["CLIENTID"]);

        Assert.AreEqual("mail", providers[1].DisplayName);
        Assert.IsFalse(providers[1].Enabled);
        Assert.AreEqual("org2", providers[1].OrganizationId);
        Assert.AreEqual("993", providers[1].Settings["imapPort"]);
        CollectionAssert.AreEqual(new[] { "*.example.com" }, providers[1].AllowedHosts);
        Assert.AreEqual("ENC:x", providers[1].ClientSecret);
    }

    [TestMethod]
    public void ReadProviders_NoArray_ReturnsEmpty()
    {
        Assert.AreEqual(0, AccountConfigJson.ReadProviders(Section("""{ "Accounts": [] }""")).Count);
        Assert.AreEqual(0, AccountConfigJson.ReadProviders(Section("""{ "Providers": {} }""")).Count);
    }

    [TestMethod]
    public void ResolveAccount_RecordWins_OverInlineKeys()
    {
        var effective = Resolve("""
            { "Providers": [ { "Id": "contoso", "Type": "microsoft365",
                               "Settings": { "clientId": "record-client", "tenantId": "record-tenant" } } ] }
            """, M365Account);

        Assert.AreEqual(ProviderLinkStatus.Ok, effective.Status);
        Assert.IsNull(AccountConfigJson.DescribeProviderProblem(effective));
        Assert.AreEqual("record-client", effective.Account.ProviderConfig["clientId"]);
        Assert.AreEqual("record-tenant", effective.Account.ProviderConfig["tenantId"]);
    }

    [TestMethod]
    public void ResolveAccount_NoProviderId_KeepsInlineConfig()
    {
        var effective = Resolve("""{ "Providers": [] }""",
            """{ "Id": "work", "Provider": "microsoft365", "ProviderConfig": { "clientId": "inline-client" } }""");

        Assert.AreEqual(ProviderLinkStatus.None, effective.Status);
        Assert.IsTrue(effective.IsUsable);
        Assert.AreEqual("inline-client", effective.Account.ProviderConfig["clientId"]);
    }

    [TestMethod]
    public void ResolveAccount_MissingRecord_FailsClosed()
    {
        var effective = Resolve("""{ "Providers": [] }""", M365Account);

        Assert.AreEqual(ProviderLinkStatus.Missing, effective.Status);
        Assert.IsFalse(effective.Account.Enabled);
        Assert.AreEqual(0, effective.Account.ProviderConfig.Count, "No inline client ID may leak through.");
        StringAssert.Contains(AccountConfigJson.DescribeProviderProblem(effective), "'contoso' does not exist");
    }

    [TestMethod]
    public void ResolveAccount_DisabledRecord_FailsClosed()
    {
        var effective = Resolve("""
            { "Providers": [ { "Id": "contoso", "Type": "microsoft365", "Enabled": false,
                               "Settings": { "clientId": "c", "tenantId": "t" } } ] }
            """, M365Account);

        Assert.AreEqual(ProviderLinkStatus.Disabled, effective.Status);
        Assert.AreEqual(0, effective.Account.ProviderConfig.Count);
        StringAssert.Contains(AccountConfigJson.DescribeProviderProblem(effective), "'contoso' is disabled");
    }

    [TestMethod]
    public void ResolveAccount_RecordOfOtherOrganization_IsMissing()
    {
        var effective = Resolve("""
            { "Providers": [ { "Id": "contoso", "Type": "microsoft365", "OrganizationId": "other",
                               "Settings": { "clientId": "c", "tenantId": "t" } } ] }
            """, M365Account);

        Assert.AreEqual(ProviderLinkStatus.Missing, effective.Status);
    }

    [TestMethod]
    public void ResolveAccount_RecordOfOtherType_FailsClosed()
    {
        var effective = Resolve("""
            { "Providers": [ { "Id": "contoso", "Type": "google", "Settings": { "clientId": "c" } } ] }
            """, M365Account);

        Assert.AreEqual(ProviderLinkStatus.TypeMismatch, effective.Status);
        Assert.IsNotNull(AccountConfigJson.DescribeProviderProblem(effective));
    }

    [TestMethod]
    public void ResolveAccount_DisallowedHost_FailsClosed()
    {
        var effective = Resolve("""
            { "Providers": [ { "Id": "mail", "Type": "imap", "AllowedHosts": [ "*.example.com" ] } ] }
            """, """
            { "Id": "box", "Provider": "imap", "ProviderId": "mail",
              "ProviderConfig": { "imapHost": "imap.evil.test", "username": "u", "password": "p" } }
            """);

        Assert.AreEqual(ProviderLinkStatus.HostNotAllowed, effective.Status);
        Assert.AreEqual(0, effective.Account.ProviderConfig.Count);
    }

    [TestMethod]
    public void ResolveAccount_DecryptsGoogleSecret()
    {
        var protector = new PasswordProtector(DataProtectionProvider.Create("AdjutantTests"));
        var stored = protector.Protect("top-secret");

        var effective = Resolve($$"""
            { "Providers": [ { "Id": "g", "Type": "google", "Settings": { "clientId": "c" },
                               "ClientSecret": "{{stored}}" } ] }
            """, """
            { "Id": "mine", "Provider": "google", "ProviderId": "g",
              "ProviderConfig": { "clientId": "inline", "clientSecret": "inline-secret" } }
            """, protector.Unprotect);

        Assert.AreEqual(ProviderLinkStatus.Ok, effective.Status);
        Assert.AreEqual("c", effective.Account.ProviderConfig["clientId"]);
        Assert.AreEqual("top-secret", effective.Account.ProviderConfig["clientSecret"]);
    }

    [TestMethod]
    public void ResolveAccount_UnreadableSecret_FailsClosed()
    {
        var effective = Resolve("""
            { "Providers": [ { "Id": "g", "Type": "google", "Settings": { "clientId": "c" },
                               "ClientSecret": "ENC:not-a-valid-blob" } ] }
            """, """{ "Id": "mine", "Provider": "google", "ProviderId": "g" }""",
            _ => throw new System.Security.Cryptography.CryptographicException("bad key"));

        Assert.AreEqual(ProviderLinkStatus.SecretUnreadable, effective.Status);
        Assert.AreEqual(0, effective.Account.ProviderConfig.Count);
        StringAssert.Contains(AccountConfigJson.DescribeProviderProblem(effective), "cannot be decrypted");
    }

    [TestMethod]
    public void ResolveAccount_DuplicateIds_FirstRecordWins()
    {
        var effective = Resolve("""
            { "Providers": [
                { "Id": "contoso", "Type": "microsoft365", "Settings": { "clientId": "first", "tenantId": "t" } },
                { "Id": "CONTOSO", "Type": "microsoft365", "Enabled": false, "Settings": { "clientId": "second", "tenantId": "t" } }
            ] }
            """, M365Account);

        Assert.AreEqual(ProviderLinkStatus.Ok, effective.Status);
        Assert.AreEqual("first", effective.Account.ProviderConfig["clientId"]);
    }
}
