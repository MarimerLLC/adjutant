using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Providers.Dav;
using Adjutant.Tests.Helpers;

namespace Adjutant.Tests.Providers;

/// <summary>
/// The one merge point between a provider record and an account. The record's settings win;
/// the account adds only its own values, and a host only when the record allows it.
/// </summary>
[TestClass]
public class EffectiveProviderConfigTests
{
    private static ProviderDefinition Record(
        string type, Dictionary<string, string>? settings = null, List<string>? allowedHosts = null,
        string id = "rec", bool enabled = true, string? secret = null) => new()
    {
        Id = id,
        DisplayName = "Record",
        Type = type,
        Enabled = enabled,
        Settings = settings ?? [],
        AllowedHosts = allowedHosts ?? [],
        ClientSecret = secret
    };

    private static AccountInfo Account(string provider, Dictionary<string, string> config, string? providerId = "rec") =>
        new()
        {
            Id = "acc",
            DisplayName = "Account",
            Provider = provider,
            ProviderId = providerId,
            ProviderConfig = config
        };

    [TestMethod]
    public void AccountWithoutProviderId_KeepsItsInlineConfig()
    {
        var account = TestData.CreateAccount();

        var result = EffectiveProviderConfig.Resolve(account, null);

        Assert.AreEqual(ProviderLinkStatus.None, result.Status);
        Assert.AreSame(account, result.Account);
    }

    [TestMethod]
    public void RecordSettingsWin_AndAccountCannotOverrideThem()
    {
        var record = Record("microsoft365", new() { ["tenantId"] = "contoso", ["clientId"] = "app-1" });
        var account = Account("microsoft365", new() { ["TenantId"] = "evil", ["ClientId"] = "other", ["scopes"] = "Mail.Read" });

        var result = EffectiveProviderConfig.Resolve(account, record);

        Assert.AreEqual(ProviderLinkStatus.Ok, result.Status);
        Assert.AreEqual("contoso", result.Account.ProviderConfig["tenantId"]);
        Assert.AreEqual("app-1", result.Account.ProviderConfig["clientId"]);
        Assert.AreEqual("Mail.Read", result.Account.ProviderConfig["scopes"], "An account key the record does not set is kept.");
        Assert.AreEqual(3, result.Account.ProviderConfig.Count);
    }

    [TestMethod]
    [DataRow("imap", "username")]
    [DataRow("imap", "password")]
    [DataRow("imap", "sentFolder")]
    [DataRow("exchange", "password")]
    [DataRow("dav", "username")]
    [DataRow("dav", "calendarHomeSet")]
    [DataRow("ics", "icsUrl")]
    [DataRow("json", "source")]
    [DataRow("json", "oneDrivePath")]
    [DataRow("json", "authAccountId")]
    [DataRow("google", "clientSecret")]
    [DataRow("microsoft365", "someFutureKey")]
    public void ARecord_CannotSetAKeyThatIsNotItsOwn(string type, string key)
    {
        var record = Record(type, new() { [key] = "https://record.example.com/" }, allowedHosts: ["account.example.com"]);
        var account = Account(type, new() { [key.ToUpperInvariant()] = "https://account.example.com/" });

        var merged = EffectiveProviderConfig.Merge(account.ProviderConfig, record, out _);

        Assert.AreNotEqual("https://record.example.com/", merged.GetValueOrDefault(key), "The record's value has no effect.");
        if (EffectiveProviderConfig.IsAccountKey(type, key))
            Assert.AreEqual("https://account.example.com/", merged[key], "The account keeps its own value.");
        CollectionAssert.AreEqual(new[] { key }, EffectiveProviderConfig.IgnoredRecordKeys(record).ToArray());
    }

    [TestMethod]
    public void AnIgnoredHostKey_DoesNotAllowItsHost()
    {
        var record = Record("ics", new() { ["icsUrl"] = "https://record.example.com/a.ics" });

        Assert.AreEqual(ProviderLinkStatus.HostNotAllowed, EffectiveProviderConfig.Resolve(
            Account("ics", new() { ["icsUrl"] = "https://record.example.com/b.ics" }), record).Status);
    }

    [TestMethod]
    [DataRow("imap.example.com", "imap.example.com")]
    [DataRow("imap.example.com:993", "imap.example.com")]
    [DataRow("https://dav.example.com/a", "dav.example.com")]
    [DataRow("not a host", null)]
    public void DisplayHost_KeepsAnAsciiHost(string value, string? expected) =>
        Assert.AreEqual(expected, EffectiveProviderConfig.DisplayHost(value));

    [TestMethod]
    [DataRow("\u0456map.example.com")]
    [DataRow("https://\u0456map.example.com/dav")]
    public void DisplayHost_ShowsLookAlikeLettersAsPunycode(string value) =>
        StringAssert.StartsWith(EffectiveProviderConfig.DisplayHost(value), "xn--");

    [TestMethod]
    public void UnknownAccountKeys_AreLeftOut()
    {
        var record = Record("imap", new() { ["imapHost"] = "imap.example.com", ["smtpHost"] = "smtp.example.com" });
        var account = Account("imap", new() { ["username"] = "u", ["password"] = "p", ["somethingElse"] = "x" });

        var merged = EffectiveProviderConfig.Resolve(account, record).Account.ProviderConfig;

        Assert.IsFalse(merged.ContainsKey("somethingElse"));
        Assert.AreEqual("u", merged["username"]);
        Assert.AreEqual("imap.example.com", merged["imapHost"]);
    }

    [TestMethod]
    [DataRow("mail.example.com", true)]
    [DataRow("MAIL.EXAMPLE.COM.", true)]
    [DataRow("eu.mail.example.org", true)]
    [DataRow("example.org", false)]
    [DataRow("evil.com", false)]
    [DataRow("mail.example.com.evil.com", false)]
    public void AccountHost_MustMatchAllowedHosts(string host, bool allowed)
    {
        var record = Record("imap", allowedHosts: ["mail.example.com", "*.example.org"]);
        var account = Account("imap", new() { ["imapHost"] = host, ["smtpHost"] = "mail.example.com", ["username"] = "u", ["password"] = "p" });

        var result = EffectiveProviderConfig.Resolve(account, record);

        Assert.AreEqual(allowed ? ProviderLinkStatus.Ok : ProviderLinkStatus.HostNotAllowed, result.Status);
        Assert.AreEqual(allowed, result.IsUsable);
    }

    [TestMethod]
    public void UrlHosts_AreCheckedForIcsExchangeAndDav()
    {
        var ics = Record("ics", allowedHosts: ["calendar.example.com"]);
        Assert.AreEqual(ProviderLinkStatus.Ok,
            EffectiveProviderConfig.Resolve(Account("ics", new() { ["icsUrl"] = "https://calendar.example.com/a.ics" }), ics).Status);
        Assert.AreEqual(ProviderLinkStatus.HostNotAllowed,
            EffectiveProviderConfig.Resolve(Account("ics", new() { ["icsUrl"] = "https://169.254.169.254/latest" }), ics).Status);

        var ews = Record("exchange", allowedHosts: ["mail.example.com"]);
        Assert.AreEqual(ProviderLinkStatus.HostNotAllowed,
            EffectiveProviderConfig.Resolve(Account("ews", new() { ["ewsUrl"] = "https://other.example.net/EWS/Exchange.asmx" }), ews).Status);

        var dav = Record("dav", allowedHosts: ["dav.example.com"]);
        Assert.AreEqual(ProviderLinkStatus.HostNotAllowed,
            EffectiveProviderConfig.Resolve(Account("caldav", new() { ["calendarHomeSet"] = "https://evil.example.net/cal/" }), dav).Status);
    }

    [TestMethod]
    public void HostsThatTheRecordSets_AreAlwaysAllowed()
    {
        var record = Record("dav", new() { ["caldavUrl"] = "https://dav.example.com/" });
        var account = Account("dav", new() { ["calendarHomeSet"] = "https://dav.example.com/calendars/me/", ["username"] = "u" });

        Assert.AreEqual(ProviderLinkStatus.Ok, EffectiveProviderConfig.Resolve(account, record).Status);
    }

    [TestMethod]
    public void DavPresetHosts_CountAsTheRecordsOwnHosts()
    {
        var record = Record("dav", new() { ["preset"] = "icloud" });
        var account = Account("dav", new() { ["caldavUrl"] = DavHostPolicy.IcloudCalDavEntry, ["username"] = "u" });

        Assert.AreEqual(ProviderLinkStatus.Ok, EffectiveProviderConfig.Resolve(account, record).Status);
    }

    [TestMethod]
    public void HostKeyThatTheRecordSets_IsNotChecked_BecauseTheRecordWins()
    {
        var record = Record("exchange", new() { ["ewsUrl"] = "https://mail.example.com/EWS/Exchange.asmx" });
        var account = Account("exchange", new() { ["ewsUrl"] = "https://evil.example.net/EWS/Exchange.asmx", ["username"] = "u" });

        var result = EffectiveProviderConfig.Resolve(account, record);

        Assert.AreEqual(ProviderLinkStatus.Ok, result.Status);
        Assert.AreEqual("https://mail.example.com/EWS/Exchange.asmx", result.Account.ProviderConfig["ewsUrl"]);
        Assert.AreEqual(0, EffectiveProviderConfig.FindDisallowedHosts(account.ProviderConfig, record).Count);
    }

    [TestMethod]
    [DataRow(false, "other", "google", ProviderLinkStatus.Missing)]
    [DataRow(true, "rec", "google", ProviderLinkStatus.Disabled)]
    [DataRow(false, "rec", "imap", ProviderLinkStatus.TypeMismatch)]
    public void UnusableRecord_FailsClosed(bool disabled, string recordId, string recordType, ProviderLinkStatus expected)
    {
        var record = Record(recordType, new() { ["clientId"] = "c" }, id: recordId, enabled: !disabled);
        var account = Account("gmail", new() { ["clientId"] = "c", ["clientSecret"] = "s" });

        var result = EffectiveProviderConfig.Resolve(account, record);

        Assert.AreEqual(expected, result.Status);
        Assert.IsFalse(result.IsUsable);
        Assert.IsFalse(result.Account.Enabled, "No tool may use the account.");
        Assert.AreEqual(0, result.Account.ProviderConfig.Count, "The inactive account carries no settings or secrets.");
    }

    [TestMethod]
    public void MissingRecord_FailsClosed()
    {
        var result = EffectiveProviderConfig.Resolve(Account("google", new() { ["clientId"] = "c" }), null);

        Assert.AreEqual(ProviderLinkStatus.Missing, result.Status);
        Assert.IsFalse(result.Account.Enabled);
    }

    [TestMethod]
    public void RecordInAnotherOrganization_IsTreatedAsMissing()
    {
        var record = new ProviderDefinition
        {
            Id = "rec", DisplayName = "R", Type = "google", OrganizationId = "other-org",
            Settings = new() { ["clientId"] = "c" }
        };

        Assert.AreEqual(ProviderLinkStatus.Missing,
            EffectiveProviderConfig.Resolve(Account("google", []), record).Status);
    }

    [TestMethod]
    public void ClientSecret_IsDecryptedIntoTheMergedConfig()
    {
        var record = Record("google", new() { ["clientId"] = "c" }, secret: "ENC:blob");

        var result = EffectiveProviderConfig.Resolve(Account("google", []), record, stored => stored == "ENC:blob" ? "plain" : "?");

        Assert.AreEqual("plain", result.Account.ProviderConfig["clientSecret"]);
    }

    [TestMethod]
    public void UnreadableClientSecret_FailsClosed()
    {
        var record = Record("google", new() { ["clientId"] = "c" }, secret: "ENC:blob");

        var result = EffectiveProviderConfig.Resolve(Account("google", []), record, _ => throw new InvalidOperationException("key ring lost"));

        Assert.AreEqual(ProviderLinkStatus.SecretUnreadable, result.Status);
        Assert.IsFalse(result.Account.ProviderConfig.ContainsKey("clientSecret"));
    }

    [TestMethod]
    public void MigratedAccount_HasTheSameConnectionAsBefore()
    {
        // The upgrade keeps the inline keys and adds ProviderId. The merged config must equal the
        // old inline config, so the reload does not drop cached tokens or connections.
        var inline = TestData.CreateAccount(id: "m365", providerConfig: new() { ["TenantId"] = "t", ["ClientId"] = "c" });
        var migrated = new AccountInfo
        {
            Id = inline.Id, DisplayName = inline.DisplayName, Provider = inline.Provider, ProviderId = "rec",
            ProviderConfig = inline.ProviderConfig
        };
        var record = Record("microsoft365", new() { ["tenantId"] = "t", ["clientId"] = "c" });

        var effective = EffectiveProviderConfig.Resolve(migrated, record).Account;

        Assert.IsTrue(inline.HasSameConnection(effective));
    }

    [TestMethod]
    public void AccountOnly_KeepsTheAccountsOwnValues()
    {
        var record = Record("imap", new() { ["imapHost"] = "imap.example.com", ["smtpHost"] = "smtp.example.com" });
        var built = new Dictionary<string, string>
        {
            ["imapHost"] = "imap.gmail.com", ["smtpHost"] = "", ["imapPort"] = "993",
            ["username"] = "u", ["password"] = "p", ["unknown"] = "x"
        };

        var own = EffectiveProviderConfig.AccountOnly(built, record);

        CollectionAssert.AreEquivalent(new[] { "imapPort", "username", "password" }, own.Keys.ToArray());
    }

    [TestMethod]
    [DataRow("mail.example.com", null)]
    [DataRow("*.example.com", null)]
    [DataRow("*", null)]
    [DataRow("*.com", "too broad")]
    [DataRow("mail.*.com", "not valid")]
    [DataRow("", "empty")]
    public void HostPatterns_AreValidated(string pattern, string? expectedError)
    {
        var error = ProviderDefinition.ValidateHostPattern(pattern);

        if (expectedError is null)
            Assert.IsNull(error);
        else
            StringAssert.Contains(error, expectedError);
    }

    [TestMethod]
    [DataRow("https://mail.example.com/EWS/Exchange.asmx", "mail.example.com")]
    [DataRow("imap.example.com", "imap.example.com")]
    [DataRow("imap.example.com:993", "imap.example.com")]
    [DataRow("not a host", null)]
    public void ExtractHost_ReadsUrlsAndBareHosts(string value, string? expected)
    {
        Assert.AreEqual(expected, EffectiveProviderConfig.ExtractHost(value));
    }

    [TestMethod]
    public void ADavPreset_OfTheAccount_IsKeptWhenTheRecordSetsNone()
    {
        // An iCloud account on a generic DAV record: without its preset the account would run
        // as generic DAV, and the iCloud shard redirects would fail.
        var record = Record("dav", allowedHosts: ["*.icloud.com", "caldav.icloud.com", "contacts.icloud.com"]);
        var account = Account("dav", new() { ["preset"] = DavHostPolicy.PresetIcloud, ["username"] = "u", ["password"] = "p" });

        var result = EffectiveProviderConfig.Resolve(account, record);

        Assert.AreEqual(ProviderLinkStatus.Ok, result.Status);
        Assert.AreEqual(DavHostPolicy.PresetIcloud, result.Account.ProviderConfig["preset"]);
        Assert.AreEqual(DavHostPolicy.PresetIcloud, EffectiveProviderConfig.AccountOnly(account.ProviderConfig, record)["preset"],
            "the console keeps the preset when it saves the account");
        Assert.IsTrue(EffectiveProviderConfig.IsAccountKey("dav", "preset"));
    }

    [TestMethod]
    public void ADavPreset_ThatImpliesAHostTheRecordDoesNotAllow_IsRefused()
    {
        var record = Record("dav", allowedHosts: ["dav.example.com"]);
        var account = Account("dav", new() { ["preset"] = DavHostPolicy.PresetIcloud, ["username"] = "u" });

        Assert.AreEqual(ProviderLinkStatus.HostNotAllowed, EffectiveProviderConfig.Resolve(account, record).Status);
        CollectionAssert.Contains(EffectiveProviderConfig.FindDisallowedHosts(account.ProviderConfig, record).ToList(), "preset");
    }

    [TestMethod]
    public void TheRecordsDavPreset_Wins()
    {
        var record = Record("dav", new() { ["preset"] = DavHostPolicy.PresetFastmail });
        var account = Account("dav", new() { ["preset"] = DavHostPolicy.PresetIcloud, ["username"] = "u" });

        var result = EffectiveProviderConfig.Resolve(account, record);

        Assert.AreEqual(ProviderLinkStatus.Ok, result.Status);
        Assert.AreEqual(DavHostPolicy.PresetFastmail, result.Account.ProviderConfig["preset"]);
        Assert.IsFalse(EffectiveProviderConfig.AccountOnly(account.ProviderConfig, record).ContainsKey("preset"));
    }
}
