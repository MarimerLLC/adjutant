using Adjutant.Core.Models;
using Adjutant.HttpServer.BlazorAdmin;

namespace Adjutant.Tests.BlazorAdmin;

/// <summary>
/// A legacy account goes to a member only when the member would not see settings that only the
/// instance administrator may see. The account form never sends a stored client secret to the
/// browser.
/// </summary>
[TestClass]
public class AssignOwnerAndSecretTests
{
    private static ProviderDefinition Record(string type, bool enabled = true) => new()
    {
        Id = "rec",
        DisplayName = "Record",
        Type = type,
        Enabled = enabled,
        Settings = new() { ["clientId"] = "g-client" }
    };

    private static AccountInfo Legacy(string provider, Dictionary<string, string> config, string? providerId = "rec") => new()
    {
        Id = "legacy",
        DisplayName = "Legacy",
        Provider = provider,
        ProviderId = providerId,
        ProviderConfig = config
    };

    [TestMethod]
    public void AnAccountWithItsOwnProviderSettings_CannotGoToAUser()
    {
        var inline = Legacy("google", new() { ["ClientId"] = "g-client", ["ClientSecret"] = "plain-secret" }, providerId: null);

        StringAssert.Contains(ConsoleAccess.WhyOwnerCannotBeAssigned(inline, null), "provider record");
    }

    [TestMethod]
    public void AnAccountWithAMissingOrDisabledRecord_CannotGoToAUser()
    {
        var linked = Legacy("google", new() { ["ClientId"] = "g-client" });

        Assert.IsNotNull(ConsoleAccess.WhyOwnerCannotBeAssigned(linked, null));
        Assert.IsNotNull(ConsoleAccess.WhyOwnerCannotBeAssigned(linked, Record("google", enabled: false)));
        Assert.IsNotNull(ConsoleAccess.WhyOwnerCannotBeAssigned(linked, Record("microsoft365")));
    }

    [TestMethod]
    public void AnAccountOnAnEnabledRecord_CanGoToAUser()
    {
        var linked = Legacy("google", new() { ["ClientId"] = "g-client" });

        Assert.IsNull(ConsoleAccess.WhyOwnerCannotBeAssigned(linked, Record("google")));
    }

    [TestMethod]
    public void ALocalJsonAccount_CannotGoToAUser_ButAOneDriveOneCan()
    {
        var local = Legacy("json", new() { ["source"] = "local", ["filePath"] = "/srv/data/calendar.json" });
        var oneDrive = Legacy("json", new() { ["source"] = "onedrive", ["oneDrivePath"] = "/cal.json" });

        StringAssert.Contains(ConsoleAccess.WhyOwnerCannotBeAssigned(local, Record("json")), "local JSON");
        Assert.IsNull(ConsoleAccess.WhyOwnerCannotBeAssigned(oneDrive, Record("json")));
    }

    [TestMethod]
    public void TheEditForm_DoesNotLoadTheStoredClientSecret_AndAnEmptyFieldKeepsIt()
    {
        var account = Legacy("google", new() { ["ClientId"] = "g-client", ["clientSecret"] = "stored-secret" }, providerId: null);

        var model = EditAccountFormModel.FromAccountInfo(account);

        Assert.AreEqual("", model.ClientSecret, "the browser must not receive the stored secret");
        Assert.IsTrue(model.HasStoredSecret);
        Assert.AreEqual("stored-secret", model.ToAccountInfo().ProviderConfig["ClientSecret"]);

        model.ClientSecret = " new-secret ";
        Assert.AreEqual("new-secret", model.ToAccountInfo().ProviderConfig["ClientSecret"]);
    }
}
