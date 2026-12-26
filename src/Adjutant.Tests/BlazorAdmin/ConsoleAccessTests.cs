using Adjutant.Core.Models;
using Adjutant.Core.Security;
using Adjutant.HttpServer.BlazorAdmin;
using Adjutant.Tests.Helpers;

namespace Adjutant.Tests.BlazorAdmin;

/// <summary>
/// The decision matrix of <see cref="ConsoleAccess"/>: who may do what with which account. Admin
/// roles are control plane only, so an instance administrator never edits or signs in to
/// another user's account.
/// </summary>
[TestClass]
public class ConsoleAccessTests
{
    private const string MemberEmail = "member@example.com";
    private const string AdminEmail = "admin@example.com";
    private const string OtherEmail = "other@example.com";

    private static readonly ConsoleActor Member = new(MemberEmail, UserRole.Member, IsTokenSession: false);
    private static readonly ConsoleActor Admin = new(AdminEmail, UserRole.InstanceAdmin, IsTokenSession: false);
    private static readonly ConsoleActor Token = ConsoleActor.TokenAdmin;

    private static readonly AccountInfo MemberAccount = TestData.CreateAccount(id: "member-account", owner: MemberEmail);
    private static readonly AccountInfo AdminAccount = TestData.CreateAccount(id: "admin-account", owner: AdminEmail);
    private static readonly AccountInfo OtherAccount = TestData.CreateAccount(id: "other-account", owner: OtherEmail);
    private static readonly AccountInfo LegacyAccount = TestData.CreateAccount(id: "legacy-account");
    private static readonly AccountInfo OtherOrgAccount =
        TestData.CreateAccount(id: "org-account", owner: MemberEmail, organizationId: "another-org");

    private static readonly ConsoleAccountAction[] AllActions = Enum.GetValues<ConsoleAccountAction>();

    private static void AssertAllowed(ConsoleActor? actor, AccountInfo account, params ConsoleAccountAction[] allowed)
    {
        foreach (var action in AllActions)
            Assert.AreEqual(allowed.Contains(action), ConsoleAccess.Can(actor, account, action),
                $"{actor?.Email ?? "token"} / {account.Id} / {action}");
    }

    [TestMethod]
    public void AMember_FullyControlsOwnAccounts_ButCannotClearAnAdminDisable()
    {
        AssertAllowed(Member, MemberAccount,
            ConsoleAccountAction.ViewMetadata, ConsoleAccountAction.View, ConsoleAccountAction.Edit,
            ConsoleAccountAction.SignIn, ConsoleAccountAction.Logout, ConsoleAccountAction.Delete);
    }

    [TestMethod]
    public void AMember_CannotSeeOtherUsersOrLegacyAccounts()
    {
        AssertAllowed(Member, OtherAccount);
        AssertAllowed(Member, AdminAccount);
        AssertAllowed(Member, LegacyAccount);
        Assert.AreEqual(ConsoleAccountAccess.None, ConsoleAccess.GetAccess(Member, LegacyAccount));
    }

    [TestMethod]
    public void AnInstanceAdmin_FullyControlsOwnAccounts()
    {
        AssertAllowed(Admin, AdminAccount,
            ConsoleAccountAction.ViewMetadata, ConsoleAccountAction.View, ConsoleAccountAction.Edit,
            ConsoleAccountAction.SignIn, ConsoleAccountAction.Logout, ConsoleAccountAction.Delete,
            ConsoleAccountAction.SetAdminDisabled);
    }

    [TestMethod]
    public void AnInstanceAdmin_ControlsLegacyAccounts_AndCanAssignAnOwner()
    {
        foreach (var actor in new[] { Admin, Token })
        {
            AssertAllowed(actor, LegacyAccount,
                ConsoleAccountAction.ViewMetadata, ConsoleAccountAction.View, ConsoleAccountAction.Edit,
                ConsoleAccountAction.SignIn, ConsoleAccountAction.Logout, ConsoleAccountAction.Delete,
                ConsoleAccountAction.SetAdminDisabled, ConsoleAccountAction.AssignOwner);
        }
    }

    [TestMethod]
    public void AnInstanceAdmin_GetsOnlyMetadataAndControlPlaneActionsOnAnotherUsersAccount()
    {
        foreach (var actor in new[] { Admin, Token })
        {
            Assert.AreEqual(ConsoleAccountAccess.Metadata, ConsoleAccess.GetAccess(actor, OtherAccount));
            AssertAllowed(actor, OtherAccount,
                ConsoleAccountAction.ViewMetadata, ConsoleAccountAction.Logout, ConsoleAccountAction.Delete,
                ConsoleAccountAction.SetAdminDisabled);
        }
    }

    [TestMethod]
    public void NobodyReachesAnotherOrganization_OrActsWithoutASession()
    {
        AssertAllowed(Member, OtherOrgAccount);
        AssertAllowed(Admin, OtherOrgAccount);
        AssertAllowed(null, MemberAccount);
        AssertAllowed(null, LegacyAccount);
    }

    [TestMethod]
    public void Check_GivesTheSameResultForAnInvisibleAccountAsForAnUnknownOne()
    {
        var invisible = ConsoleAccess.Check(Member, OtherAccount, ConsoleAccountAction.Edit);
        var unknown = ConsoleAccess.Check(Member, null, ConsoleAccountAction.Edit);

        Assert.IsTrue(invisible.NotFound);
        Assert.AreEqual(unknown, invisible);

        var metadataOnly = ConsoleAccess.Check(Admin, OtherAccount, ConsoleAccountAction.Edit);
        Assert.IsTrue(metadataOnly.Forbidden);
    }

    [TestMethod]
    public void Visible_ListsOwnAndLegacyAsFull_AndOtherUsersAsMetadata()
    {
        AccountInfo[] all = [MemberAccount, AdminAccount, OtherAccount, LegacyAccount, OtherOrgAccount];

        CollectionAssert.AreEquivalent(new[] { "member-account" },
            ConsoleAccess.Visible(Member, all).Select(a => a.Id).ToArray());
        CollectionAssert.AreEquivalent(new[] { "member-account" },
            ConsoleAccess.Visible(Member, all, ConsoleAccountAccess.Metadata).Select(a => a.Id).ToArray());
        CollectionAssert.AreEquivalent(new[] { "admin-account", "legacy-account" },
            ConsoleAccess.Visible(Admin, all).Select(a => a.Id).ToArray());
        CollectionAssert.AreEquivalent(new[] { "member-account", "admin-account", "other-account", "legacy-account" },
            ConsoleAccess.Visible(Admin, all, ConsoleAccountAccess.Metadata).Select(a => a.Id).ToArray());
        CollectionAssert.AreEquivalent(new[] { "legacy-account" },
            ConsoleAccess.Visible(Token, all).Select(a => a.Id).ToArray());
    }

    [TestMethod]
    public void AnAccountAlreadyOwned_CannotBeGivenToAnotherOwner()
    {
        Assert.IsFalse(ConsoleAccess.Can(Admin, OtherAccount, ConsoleAccountAction.AssignOwner));
        Assert.IsFalse(ConsoleAccess.Can(Admin, AdminAccount, ConsoleAccountAction.AssignOwner));
    }

    [TestMethod]
    public void NewAccounts_BelongToTheActor_AndTheTokenCreatesLegacyAccounts()
    {
        Assert.AreEqual(MemberEmail, ConsoleAccess.OwnerForNewAccount(Member));
        Assert.IsNull(ConsoleAccess.OwnerForNewAccount(Token));
    }

    // ---- Provider records and local JSON files ----

    private static readonly ProviderDefinition JsonRecord = new() { Id = "json-files", DisplayName = "JSON", Type = "json" };
    private static readonly ProviderDefinition GoogleRecord = new() { Id = "google-app", DisplayName = "Google", Type = "google" };

    private static AccountInfo JsonAccount(Dictionary<string, string> config, string? providerId = "json-files") => new()
    {
        Id = "json-account",
        Owner = MemberEmail,
        DisplayName = "JSON",
        Provider = "json",
        ProviderId = providerId,
        ProviderConfig = config
    };

    [TestMethod]
    public void AMember_MustUseAnEnabledProviderRecord()
    {
        var inline = TestData.CreateAccount(owner: MemberEmail, provider: "google");
        Assert.IsNotNull(ConsoleAccess.CheckAccountSettings(Member, inline, null));
        Assert.IsNull(ConsoleAccess.CheckAccountSettings(Admin, inline, null), "an admin may enter provider settings");

        var withRecord = new AccountInfo
        {
            Id = "g", Owner = MemberEmail, DisplayName = "G", Provider = "google", ProviderId = "google-app"
        };
        Assert.IsNull(ConsoleAccess.CheckAccountSettings(Member, withRecord, GoogleRecord));

        var disabled = new ProviderDefinition { Id = "google-app", DisplayName = "Google", Type = "google", Enabled = false };
        Assert.IsNotNull(ConsoleAccess.CheckAccountSettings(Member, withRecord, disabled), "a new link to a disabled record");
        Assert.IsNull(ConsoleAccess.CheckAccountSettings(Member, withRecord, disabled, keepsDisabledRecord: true),
            "an update that keeps the record it had");
    }

    [TestMethod]
    [DataRow("local", null)]
    [DataRow(null, "/data/calendar.json")]
    [DataRow("onedrive", "/data/calendar.json")]
    public void AMember_CannotUseALocalJsonFile(string? source, string? filePath)
    {
        var config = new Dictionary<string, string>();
        if (source is not null)
            config["source"] = source;
        if (filePath is not null)
            config["filePath"] = filePath;

        var error = ConsoleAccess.CheckAccountSettings(Member, JsonAccount(config), JsonRecord);

        StringAssert.Contains(error, "local JSON files");
        Assert.IsNull(ConsoleAccess.CheckAccountSettings(Admin, JsonAccount(config), JsonRecord));
    }

    [TestMethod]
    public void AMember_CanUseAOneDriveJsonFile()
    {
        var config = new Dictionary<string, string> { ["source"] = "onedrive", ["oneDrivePath"] = "/Apps/adjutant/calendar.json" };

        Assert.IsNull(ConsoleAccess.CheckAccountSettings(Member, JsonAccount(config), JsonRecord));
    }

    [TestMethod]
    public void AMember_CannotGetALocalFileFromTheRecordEither()
    {
        // A record cannot set the source or a file path, so it cannot point the account at a local file.
        var localRecord = new ProviderDefinition
        {
            Id = "json-files", DisplayName = "JSON", Type = "json",
            Settings = new() { ["source"] = "local", ["filePath"] = "/data/calendar.json" }
        };
        var account = JsonAccount(new() { ["source"] = "onedrive", ["oneDrivePath"] = "/calendar.json" });

        Assert.IsFalse(ConsoleAccess.UsesLocalFile(account, localRecord));
        Assert.IsNull(ConsoleAccess.CheckAccountSettings(Member, account, localRecord));
        Assert.IsNotNull(ConsoleAccess.CheckAccountSettings(Member, JsonAccount(new()), localRecord),
            "without a source of its own, the account would read a local file");
    }

    [TestMethod]
    public void TheFormModel_ProducesAnAccountThatTheCheckRefuses()
    {
        // The Blazor form builds the account; the page then runs the same check as the API.
        var model = new CreateAccountFormModel
        {
            Id = "json-account", DisplayName = "JSON", Provider = "json", Owner = MemberEmail,
            JsonSource = "local", FilePath = "/data/calendar.json"
        };
        model.SelectProviderRecord(JsonRecord);

        var account = model.ToAccountInfo(null);

        Assert.IsNotNull(ConsoleAccess.CheckAccountSettings(Member, account, JsonRecord));

        model.JsonSource = "onedrive";
        Assert.IsNull(ConsoleAccess.CheckAccountSettings(Member, model.ToAccountInfo(null), JsonRecord));
    }
}
