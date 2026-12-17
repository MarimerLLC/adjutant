using Adjutant.Core.Configuration;
using Adjutant.Core.Models;

namespace Adjutant.Tests.Configuration;

/// <summary>
/// The CLI writes an account again with new settings. The record's settings win over the
/// account's, so the account keeps its provider record only when the record would not change or
/// refuse any of the new values. Otherwise the new settings would be ignored without a word.
/// </summary>
[TestClass]
public class ProviderLinkOnReplaceTests
{
    private static readonly ProviderDefinition GoogleRecord = Google();

    private static ProviderDefinition Google(
        string type = "google", string organizationId = AccountInfo.DefaultOrganizationId,
        string secret = "protected:g-secret") => new()
    {
        Id = "google-app",
        DisplayName = "Google",
        Type = type,
        OrganizationId = organizationId,
        Settings = new() { ["clientId"] = "g-client" },
        ClientSecret = secret
    };

    private static readonly ProviderDefinition ImapRecord = new()
    {
        Id = "mail",
        DisplayName = "Mail",
        Type = "imap",
        Settings = new() { ["imapHost"] = "imap.example.com" },
        AllowedHosts = ["smtp.example.com"]
    };

    private static string Unprotect(string value) =>
        value.StartsWith("protected:", StringComparison.Ordinal) ? value["protected:".Length..] : throw new FormatException();

    private static AccountInfo Account(string provider, Dictionary<string, string> config) => new()
    {
        Id = "acct",
        DisplayName = "Account",
        Provider = provider,
        ProviderConfig = config
    };

    [TestMethod]
    public void TheSameSettings_KeepTheLink()
    {
        var replacement = Account("google", new() { ["ClientId"] = "g-client", ["clientSecret"] = "g-secret" });

        Assert.IsNull(AccountConfigJson.WhyProviderLinkIsDropped(replacement, GoogleRecord, Unprotect));
    }

    [TestMethod]
    public void AnotherClientId_DropsTheLink()
    {
        var replacement = Account("google", new() { ["clientId"] = "other-client", ["clientSecret"] = "g-secret" });

        StringAssert.Contains(AccountConfigJson.WhyProviderLinkIsDropped(replacement, GoogleRecord, Unprotect), "clientId");
    }

    [TestMethod]
    public void AnotherSecret_OrASecretThatCannotBeCompared_DropsTheLink()
    {
        var other = Account("google", new() { ["clientId"] = "g-client", ["clientSecret"] = "new-secret" });
        var same = Account("google", new() { ["clientId"] = "g-client", ["clientSecret"] = "g-secret" });

        Assert.IsNotNull(AccountConfigJson.WhyProviderLinkIsDropped(other, GoogleRecord, Unprotect));
        Assert.IsNotNull(AccountConfigJson.WhyProviderLinkIsDropped(same, GoogleRecord, unprotectSecret: null),
            "with no key to decrypt the record's secret, the secrets cannot be compared");
        Assert.IsNotNull(AccountConfigJson.WhyProviderLinkIsDropped(same, Google(secret: "unreadable"), Unprotect),
            "a secret that cannot be decrypted drops the link");
    }

    [TestMethod]
    public void AMissingRecord_AnotherType_OrAnotherOrganization_DropsTheLink()
    {
        var replacement = Account("google", new() { ["clientId"] = "g-client" });

        Assert.IsNotNull(AccountConfigJson.WhyProviderLinkIsDropped(replacement, record: null));
        Assert.IsNotNull(AccountConfigJson.WhyProviderLinkIsDropped(replacement, Google(type: "microsoft365")));
        Assert.IsNotNull(AccountConfigJson.WhyProviderLinkIsDropped(replacement, Google(organizationId: "other-org")));
    }

    [TestMethod]
    public void TheAccountsOwnValues_KeepTheLink_ButADisallowedHostDropsIt()
    {
        var own = Account("imap", new() { ["imapHost"] = "imap.example.com", ["smtpHost"] = "smtp.example.com",
            ["username"] = "u", ["password"] = "p" });
        var otherHost = Account("imap", new() { ["smtpHost"] = "smtp.evil.example", ["username"] = "u" });
        var otherImap = Account("imap", new() { ["imapHost"] = "imap.other.example", ["username"] = "u" });

        Assert.IsNull(AccountConfigJson.WhyProviderLinkIsDropped(own, ImapRecord));
        StringAssert.Contains(AccountConfigJson.WhyProviderLinkIsDropped(otherHost, ImapRecord), "smtpHost");
        StringAssert.Contains(AccountConfigJson.WhyProviderLinkIsDropped(otherImap, ImapRecord), "imapHost",
            "the record's IMAP host would win over the new one");
    }

    [TestMethod]
    public void AKeyThatTheRecordDoesNotSet_AndTheAccountMayNotSet_DropsTheLink()
    {
        var replacement = Account("google", new() { ["clientId"] = "g-client", ["tenantId"] = "contoso" });

        StringAssert.Contains(AccountConfigJson.WhyProviderLinkIsDropped(replacement, GoogleRecord), "tenantId");
    }
}
