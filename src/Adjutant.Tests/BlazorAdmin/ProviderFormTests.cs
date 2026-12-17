using Adjutant.Auth;
using Adjutant.Core.Models;
using Adjutant.HttpServer.BlazorAdmin;

namespace Adjutant.Tests.BlazorAdmin;

/// <summary>
/// The console forms: the Providers page form keeps the client secret write-only, and an
/// account form with a provider record stores only the account's own values.
/// </summary>
[TestClass]
public class ProviderFormTests
{
    private static readonly ProviderDefinition ImapTemplate = new()
    {
        Id = "company-mail",
        DisplayName = "Company mail",
        Type = "imap",
        Settings = new() { ["imapHost"] = "imap.example.com", ["smtpHost"] = "smtp.example.com" }
    };

    private static readonly ProviderDefinition GoogleRecord = new()
    {
        Id = "family-google",
        DisplayName = "Family Google",
        Type = "google",
        Settings = new() { ["clientId"] = "client-1" },
        ClientSecret = "ENC:stored"
    };

    [TestMethod]
    public void ProviderForm_NeverLoadsTheStoredSecret_AndAnEmptyFieldKeepsIt()
    {
        var form = ProviderFormModel.FromDefinition(GoogleRecord);

        Assert.AreEqual("", form.ClientSecret);
        Assert.IsTrue(form.HasStoredSecret);
        Assert.IsNull(form.ToDefinition().ClientSecret, "Null tells the service to keep the stored secret.");

        form.ClientSecret = "new-secret";
        Assert.AreEqual("new-secret", form.ToDefinition().ClientSecret);
    }

    [TestMethod]
    public void ProviderForm_BuildsTheSettingsOfItsType()
    {
        var form = new ProviderFormModel
        {
            Id = "mail", DisplayName = "Mail", Type = "imap",
            ImapHost = "imap.example.com", ImapPort = "993", ClientId = "ignored",
            AllowedHosts = "mail.example.com\n*.example.org, other.example.net"
        };

        var definition = form.ToDefinition();

        CollectionAssert.AreEquivalent(new[] { "imapHost", "imapPort" }, definition.Settings.Keys.ToArray());
        CollectionAssert.AreEqual(new[] { "mail.example.com", "*.example.org", "other.example.net" }, definition.AllowedHosts);
        Assert.IsTrue(AccountValidation.ValidateProviderDefinition(definition).IsValid);
    }

    [TestMethod]
    public void ProviderForm_KeepsSettingsItDoesNotShow()
    {
        var stored = new ProviderDefinition
        {
            Id = "m365", DisplayName = "M365", Type = "microsoft365",
            Settings = new() { ["tenantId"] = "t", ["clientId"] = "c", ["custom"] = "kept" }
        };

        var definition = ProviderFormModel.FromDefinition(stored).ToDefinition();

        Assert.AreEqual("kept", definition.Settings["custom"]);
    }

    [TestMethod]
    public void ProviderForm_KeepsTheScopesOfAGoogleRecord()
    {
        // The form shows no scopes field for Google, but "scopes" is a form key, so it is not
        // kept with the other settings. A value added by hand in the file must survive a save.
        var stored = new ProviderDefinition
        {
            Id = "family-google", DisplayName = "Family Google", Type = "google",
            Settings = new() { ["clientId"] = "client-1", ["scopes"] = "https://www.googleapis.com/auth/gmail.readonly" }
        };

        var form = ProviderFormModel.FromDefinition(stored);
        form.DisplayName = "Renamed";
        var definition = form.ToDefinition();

        Assert.AreEqual("https://www.googleapis.com/auth/gmail.readonly", definition.Settings["scopes"]);
        Assert.AreEqual("client-1", definition.Settings["clientId"]);
    }

    [TestMethod]
    public void NewAccountWithARecord_StoresOnlyItsOwnValues()
    {
        var form = new CreateAccountFormModel
        {
            Id = "alice-mail", DisplayName = "Alice", Provider = "imap", Username = "alice", Password = "pw"
        };
        form.SelectProviderRecord(ImapTemplate);

        var account = form.ToAccountInfo();

        Assert.AreEqual("company-mail", account.ProviderId);
        Assert.IsFalse(account.ProviderConfig.ContainsKey("imapHost"), "The record supplies the host.");
        Assert.IsFalse(account.ProviderConfig.ContainsKey("smtpHost"));
        Assert.AreEqual("alice", account.ProviderConfig["username"]);
        Assert.IsTrue(form.IsSetByProvider("imapHost"), "The form hides the host field.");
        Assert.IsFalse(form.IsSetByProvider("imapPort"));

        var effective = form.ToEffectiveAccountInfo();
        Assert.AreEqual("imap.example.com", effective.ProviderConfig["imapHost"]);
        Assert.IsTrue(AccountValidation.ValidateAccountWithProvider(account, ImapTemplate).IsValid);
    }

    [TestMethod]
    public void NewOAuthAccountWithARecord_StoresNoAppRegistration()
    {
        var form = new CreateAccountFormModel
        {
            Id = "alice-gmail", DisplayName = "Alice", Provider = "google", ClientId = "typed", ClientSecret = "typed"
        };
        form.SelectProviderRecord(GoogleRecord);

        var account = form.ToAccountInfo();

        Assert.AreEqual(0, account.ProviderConfig.Count);
        Assert.IsTrue(AccountValidation.ValidateAccountWithProvider(account, GoogleRecord).IsValid);
    }

    [TestMethod]
    public void SelectingAnAllowlistRecord_ClearsTheDefaultHosts()
    {
        var allowlist = new ProviderDefinition
        {
            Id = "any-mail", DisplayName = "Any mail", Type = "imap", AllowedHosts = ["*.example.com"]
        };
        var form = new CreateAccountFormModel { Id = "a", DisplayName = "A", Provider = "imap", Username = "u", Password = "p" };

        form.SelectProviderRecord(allowlist);

        Assert.AreEqual("", form.ImapHost, "The Gmail default must not go to a record that does not allow it.");
        var (valid, _) = AccountValidation.ValidateAccountWithProvider(form.ToAccountInfo(), allowlist);
        Assert.IsFalse(valid, "The user must enter an allowed host.");

        form.ImapHost = "imap.example.com";
        form.SmtpHost = "smtp.example.com";
        Assert.IsTrue(AccountValidation.ValidateAccountWithProvider(form.ToAccountInfo(), allowlist).IsValid);

        form.SmtpHost = "smtp.evil.net";
        var (allowed, error) = AccountValidation.ValidateAccountWithProvider(form.ToAccountInfo(), allowlist);
        Assert.IsFalse(allowed);
        StringAssert.Contains(error, "smtpHost");
    }

    [TestMethod]
    public void EditingAMigratedAccount_KeepsItsInlineAppRegistrationForADowngrade()
    {
        var stored = new AccountInfo
        {
            Id = "work", DisplayName = "Work", Provider = "microsoft365", ProviderId = "contoso",
            ProviderConfig = new() { ["TenantId"] = "t", ["ClientId"] = "c" }
        };
        var record = new ProviderDefinition
        {
            Id = "contoso", DisplayName = "Contoso", Type = "microsoft365",
            Settings = new() { ["tenantId"] = "t", ["clientId"] = "c" }
        };
        var form = EditAccountFormModel.FromAccountInfo(stored);
        form.SelectedProvider = record;
        form.DisplayName = "Renamed";

        var saved = form.ToAccountInfo();

        Assert.AreEqual("contoso", saved.ProviderId);
        Assert.AreEqual("Renamed", saved.DisplayName);
        Assert.AreEqual("t", saved.ProviderConfig["TenantId"]);
        Assert.AreEqual("c", saved.ProviderConfig["ClientId"]);
    }

    [TestMethod]
    public void EditingAndChoosingNoRecord_RemovesTheLink()
    {
        var stored = new AccountInfo
        {
            Id = "work", DisplayName = "Work", Provider = "microsoft365", ProviderId = "contoso",
            ProviderConfig = new() { ["TenantId"] = "t", ["ClientId"] = "c" }
        };
        var form = EditAccountFormModel.FromAccountInfo(stored);

        form.SelectProviderRecord(null);
        var saved = form.ToAccountInfo();

        Assert.IsNull(saved.ProviderId);
        Assert.AreEqual("c", saved.ProviderConfig["ClientId"]);
    }
}
