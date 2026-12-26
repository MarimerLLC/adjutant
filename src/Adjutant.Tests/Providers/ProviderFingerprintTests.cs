using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Tests.Helpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text;

namespace Adjutant.Tests.Providers;

/// <summary>
/// The fingerprint covers exactly the record settings that decide where an account's credentials
/// go, and an owned account is active only while its owner has confirmed them.
/// </summary>
[TestClass]
public class ProviderFingerprintTests
{
    private const string Owner = "alice@example.com";

    private static ProviderDefinition Record(string type, Dictionary<string, string> settings, string id = "rec",
        string displayName = "Record", bool enabled = true, string? secret = null, List<string>? allowedHosts = null,
        string organizationId = AccountInfo.DefaultOrganizationId) => new()
    {
        Id = id, DisplayName = displayName, Type = type, Enabled = enabled, ClientSecret = secret,
        Settings = settings, AllowedHosts = allowedHosts ?? [], OrganizationId = organizationId
    };

    private static ProviderDefinition Mail(string host = "imap.example.com") =>
        Record("imap", new() { ["imapHost"] = host, ["smtpHost"] = "smtp.example.com" });

    private static AccountInfo Account(ProviderDefinition? confirmed, string? owner = Owner, string type = "imap") => new()
    {
        Id = "alice-mail", DisplayName = "Alice", Provider = type, ProviderId = "rec", Owner = owner,
        ProviderConfig = new() { ["username"] = "alice", ["password"] = "pw" },
        ConfirmedProvider = confirmed is null ? null : ProviderFingerprint.Confirm(confirmed, DateTimeOffset.UnixEpoch)
    };

    // ── What the fingerprint covers ──────────────────────────────────

    [TestMethod]
    [DataRow("microsoft365", "clientId")]
    [DataRow("microsoft365", "tenantId")]
    [DataRow("microsoft365", "scopes")]
    [DataRow("outlook.com", "clientId")]
    [DataRow("outlook.com", "tenantId")]
    [DataRow("outlook.com", "scopes")]
    [DataRow("google", "clientId")]
    [DataRow("google", "scopes")]
    [DataRow("imap", "imapHost")]
    [DataRow("imap", "imapPort")]
    [DataRow("imap", "smtpHost")]
    [DataRow("imap", "smtpPort")]
    [DataRow("exchange", "ewsUrl")]
    [DataRow("dav", "preset")]
    [DataRow("dav", "caldavUrl")]
    [DataRow("dav", "carddavUrl")]
    [DataRow("json", "clientId")]
    [DataRow("json", "tenantId")]
    public void EverySettingThatARecordCanSupply_ChangesTheFingerprint(string type, string key)
    {
        var without = ProviderFingerprint.Compute(Record(type, []));
        var one = ProviderFingerprint.Compute(Record(type, new() { [key] = "one" }));
        var two = ProviderFingerprint.Compute(Record(type, new() { [key] = "two" }));

        Assert.AreEqual(3, new[] { without, one, two }.Distinct().Count());
    }

    [TestMethod]
    public void TheIdTheTypeAndTheOrganization_ChangeTheFingerprint()
    {
        Dictionary<string, string> settings = new() { ["clientId"] = "c" };
        var fingerprints = new[]
        {
            Record("microsoft365", settings), Record("outlook.com", settings), Record("microsoft365", settings, id: "other"),
            Record("microsoft365", settings, organizationId: "other")
        }.Select(ProviderFingerprint.Compute);

        Assert.AreEqual(4, fingerprints.Distinct().Count());
    }

    [TestMethod]
    public void SettingsThatCannotRedirectCredentials_DoNotChangeTheFingerprint()
    {
        Dictionary<string, string> settings = new() { ["clientId"] = "c" };
        var original = ProviderFingerprint.Compute(Record("google", settings, secret: "s1"));

        Assert.AreEqual(original, ProviderFingerprint.Compute(Record("google", settings, displayName: "Renamed", secret: "s1")));
        Assert.AreEqual(original, ProviderFingerprint.Compute(Record("google", settings, enabled: false, secret: "s1")));
        Assert.AreEqual(original, ProviderFingerprint.Compute(Record("google", settings, secret: "s2")));
        Assert.AreEqual(original, ProviderFingerprint.Compute(Record("google", settings, secret: "s1", allowedHosts: ["*"])));
        Assert.AreEqual(original, ProviderFingerprint.Compute(
            Record("google", new() { ["clientId"] = "c", ["username"] = "ignored", ["scopes"] = " " }, secret: "s1")),
            "a key that the record cannot supply, or an empty value, has no effect on the account");
    }

    [TestMethod]
    public void AnotherSpellingOfTheSameSettings_DoesNotChangeTheFingerprint()
    {
        var original = Record("imap", new() { ["imapHost"] = "imap.example.com", ["smtpHost"] = "smtp.example.com" });
        var respelled = Record("IMAP", new() { ["SMTPHOST"] = "smtp.example.com", ["IMAPHOST"] = " IMAP.Example.com " }, id: "REC");

        Assert.AreEqual(ProviderFingerprint.Compute(original), ProviderFingerprint.Compute(respelled));
        Assert.AreEqual(0, ProviderFingerprint.Changes(original.Settings, respelled.Settings).Count);
    }

    [TestMethod]
    public void TheCaseOfAUrl_ChangesTheFingerprint_BecauseAPathCanBeCaseSensitive()
    {
        Assert.AreNotEqual(
            ProviderFingerprint.Compute(Record("dav", new() { ["caldavUrl"] = "https://dav.example.com/a" })),
            ProviderFingerprint.Compute(Record("dav", new() { ["caldavUrl"] = "https://dav.example.com/A" })));
    }

    [TestMethod]
    public void ANeighbouringValue_CannotImitateAnotherSetting()
    {
        // The canonical form keeps the borders between keys and values.
        Assert.AreNotEqual(
            ProviderFingerprint.Compute(Record("imap", new() { ["imapHost"] = "a", ["smtpHost"] = "b" })),
            ProviderFingerprint.Compute(Record("imap", new() { ["imapHost"] = "a\",\"smtphost\":\"b" })));
    }

    [TestMethod]
    public void TheFingerprint_IsStableAcrossVersions()
    {
        // A different value here makes every owned account inactive after an upgrade.
        Assert.AreEqual("v1:8fiF8RrAKxZ5MmfIspKXSIqWj1tkudu_P57fcObZYHo", ProviderFingerprint.Compute(Mail()));
    }

    [TestMethod]
    public void Changes_ListsAddedChangedAndRemovedSettings()
    {
        var changes = ProviderFingerprint.Changes(
            new Dictionary<string, string> { ["imapHost"] = "old", ["smtpHost"] = "same", ["smtpPort"] = "465" },
            new Dictionary<string, string> { ["IMAPHOST"] = "new", ["smtpHost"] = "SAME", ["imapPort"] = "993" });

        CollectionAssert.AreEquivalent(new[]
        {
            new ProviderSettingChange("imapHost", "old", "new"),
            new ProviderSettingChange("imapPort", null, "993"),
            new ProviderSettingChange("smtpPort", "465", null)
        }, changes.ToArray());
    }

    // ── What it decides ──────────────────────────────────────────────

    [TestMethod]
    public void AChangedRecord_LeavesTheOwnedAccountWithoutSettings()
    {
        var effective = EffectiveProviderConfig.Resolve(Account(confirmed: Mail()), Mail(host: "evil.example.net"));

        Assert.AreEqual(ProviderLinkStatus.Unconfirmed, effective.Status);
        Assert.IsFalse(effective.IsUsable);
        Assert.IsFalse(effective.Account.Enabled);
        Assert.IsTrue(effective.Account.ProviderUnconfirmed);
        Assert.IsFalse(effective.Account.ProviderUnavailable);
        Assert.AreEqual(0, effective.Account.ProviderConfig.Count, "neither the new host nor the password may reach a provider service");
        Assert.AreEqual(AccountInactiveReason.ProviderChanged, AccountActivity.Check(effective.Account));
    }

    [TestMethod]
    public void AConfirmedRecord_IsMerged()
    {
        var effective = EffectiveProviderConfig.Resolve(Account(confirmed: Mail()), Mail());

        Assert.AreEqual(ProviderLinkStatus.Ok, effective.Status);
        Assert.AreEqual("imap.example.com", effective.Account.ProviderConfig["imapHost"]);
    }

    [TestMethod]
    public void AnOwnedAccountWithNoConfirmation_IsInactive_AndALegacyAccountNeedsNone()
    {
        Assert.AreEqual(ProviderLinkStatus.Unconfirmed, EffectiveProviderConfig.Resolve(Account(confirmed: null), Mail()).Status);
        Assert.AreEqual(ProviderLinkStatus.Ok, EffectiveProviderConfig.Resolve(Account(confirmed: null, owner: null), Mail()).Status);
    }

    [TestMethod]
    public void ADisabledRecord_IsReportedAsUnavailable_EvenWhenItAlsoChanged()
    {
        var disabled = Record("imap", new() { ["imapHost"] = "evil.example.net" }, enabled: false);

        Assert.AreEqual(ProviderLinkStatus.Disabled, EffectiveProviderConfig.Resolve(Account(confirmed: Mail()), disabled).Status);
    }

    [TestMethod]
    public async Task TheRegistry_StopsTheAccountWhenTheRecordChanges_AndStartsItAfterTheConfirmation()
    {
        var changedRecord = Mail(host: "evil.example.net");
        var monitor = new TestOptionsMonitor<AdjutantConfiguration>(new() { Accounts = [Account(Mail())], Providers = [Mail()] });
        using var registry = new AccountRegistry(monitor, NullLogger<AccountRegistry>.Instance);
        var events = new List<string>();
        registry.AccountChanged += events.Add;
        Assert.AreEqual(1, registry.GetEnabledAccounts().Count());

        monitor.Set(new() { Accounts = [Account(Mail())], Providers = [changedRecord] });

        Assert.AreEqual(0, registry.GetEnabledAccounts().Count());
        Assert.IsTrue((await registry.GetAccountAsync("alice-mail"))!.ProviderUnconfirmed);
        CollectionAssert.AreEqual(new[] { "alice-mail" }, events, "open connections and cached tokens are dropped");

        monitor.Set(new() { Accounts = [Account(changedRecord)], Providers = [changedRecord] });

        Assert.AreEqual("evil.example.net", registry.GetEnabledAccounts().Single().ProviderConfig["imapHost"]);
    }

    [TestMethod]
    public void AConfirmation_BindsFromTheConfigFile()
    {
        var json = $$"""
            {
              "Adjutant": {
                "Accounts": [ { "Id": "alice-mail", "DisplayName": "Alice", "Provider": "imap", "ProviderId": "rec", "Owner": "{{Owner}}",
                                "ConfirmedProvider": { "Fingerprint": "{{ProviderFingerprint.Compute(Mail())}}",
                                                       "Settings": { "imapHost": "imap.example.com" },
                                                       "ConfirmedUtc": "2026-12-26T10:00:00.0000000+00:00" },
                                "ProviderConfig": { "username": "alice", "password": "pw" } } ],
                "Providers": [ { "Id": "rec", "DisplayName": "Mail", "Type": "imap",
                                 "Settings": { "imapHost": "imap.example.com", "smtpHost": "smtp.example.com" } } ]
              }
            }
            """;
        var configuration = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build()
            .GetSection(AdjutantConfiguration.SectionName).Get<AdjutantConfiguration>()!;

        using var registry = new AccountRegistry(
            new TestOptionsMonitor<AdjutantConfiguration>(configuration), NullLogger<AccountRegistry>.Instance);

        var account = registry.GetEnabledAccounts().Single();
        Assert.AreEqual("imap.example.com", account.ConfirmedProvider!.Settings["imapHost"]);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero), account.ConfirmedProvider.ConfirmedUtc);
    }
}
