using System.Text.Json;
using System.Text.Json.Nodes;
using Adjutant.Cli.Commands;
using Adjutant.Core.Models;

namespace Adjutant.Tests.Cli;

[TestClass]
public class AccountConfigurationEntryTests
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"adjutant-write-{Guid.NewGuid():N}.json");

    [TestCleanup]
    public void Cleanup() => File.Delete(_path);

    private async Task<JsonNode> WriteAsync(string json, string accountId)
    {
        await File.WriteAllTextAsync(_path, json);
        await AccountConfigurationEntry.WriteAsync(
            _path, accountId, "New Name", "imap", ["example.com"], 2,
            new Dictionary<string, string> { ["imapHost"] = "mail.example.com" },
            AccountPermissions.All.With(AccountPermission.EmailSend, false));
        return JsonNode.Parse(await File.ReadAllTextAsync(_path))!;
    }

    [TestMethod]
    public async Task Write_AddsTheAccount_AndKeepsTheRestOfTheFile()
    {
        var root = await WriteAsync("""
            {
              "Adjutant": { "Accounts": [{ "id": "other" }], "ExternalBaseUrl": "https://example.com" },
              "AdminAuth": { "AllowedEmails": ["someone@example.com"] }
            }
            """, "new");

        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse("""{ "id": "other" }"""), root["Adjutant"]!["Accounts"]![0]));
        Assert.AreEqual("https://example.com", (string?)root["Adjutant"]!["ExternalBaseUrl"]);
        Assert.AreEqual("someone@example.com", (string?)root["AdminAuth"]!["AllowedEmails"]![0]);

        var account = AccountConfigurationEntry.Read(
            root["Adjutant"]!["Accounts"]![1].Deserialize<Dictionary<string, JsonElement>>()!);
        Assert.AreEqual("new", account.Id);
        Assert.AreEqual("New Name", account.DisplayName);
        Assert.AreEqual("imap", account.Provider);
        Assert.AreEqual(2, account.Priority);
        CollectionAssert.AreEqual(new[] { "example.com" }, account.Domains);
        Assert.AreEqual("mail.example.com", account.ProviderConfig["imapHost"]);
        Assert.IsFalse(account.Permissions.EmailSend);
        Assert.IsTrue(account.Permissions.EmailRead);
    }

    [TestMethod]
    public async Task Write_UsesTheSectionNamesOfTheFile()
    {
        var root = await WriteAsync("""{ "adjutant": { "accounts": [{ "id": "other" }] } }""", "new");

        Assert.AreEqual(1, root.AsObject().Count, "a second Adjutant section would make the file unloadable");
        Assert.AreEqual(1, root["adjutant"]!.AsObject().Count);
        Assert.AreEqual(2, root["adjutant"]!["accounts"]!.AsArray().Count);
    }

    [TestMethod]
    public async Task Write_CreatesMissingSections()
    {
        var root = await WriteAsync("{}", "new");

        Assert.AreEqual("new", (string?)root["Adjutant"]!["Accounts"]![0]!["Id"]);
    }

    [TestMethod]
    public async Task Write_ReplacesTheAccountWithTheSameId()
    {
        var root = await WriteAsync("""
            { "Adjutant": { "Accounts": [{ "id": "mail", "displayName": "Old Name", "AdminDisabled": true }] } }
            """, "mail");

        var account = root["Adjutant"]!["Accounts"]!.AsArray().Single()!;
        Assert.AreEqual("New Name", (string?)account["DisplayName"]);
        Assert.IsNull(account["displayName"]);
        Assert.IsTrue((bool?)account["AdminDisabled"]);
    }

    [TestMethod]
    [DataRow("""{ "Adjutant": { "Accounts": [] } }""", true)]
    [DataRow("""{ "adjutant": { "accounts": [] } }""", true)]
    [DataRow("""{ "Adjutant": {} }""", false)]
    [DataRow("""{}""", false)]
    [DataRow("""[]""", false)]
    public void TryGetAccounts_IgnoresTheCaseOfTheSectionNames(string json, bool expected)
    {
        using var document = JsonDocument.Parse(json);

        Assert.AreEqual(expected, AccountConfigurationEntry.TryGetAccounts(document.RootElement, out _, out _));
    }
}
