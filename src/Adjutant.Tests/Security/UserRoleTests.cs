using System.Security.Claims;
using Adjutant.Core.Configuration;
using Adjutant.Core.Security;
using Adjutant.HttpServer.BlazorAdmin;
using Microsoft.Extensions.Logging.Abstractions;

namespace Adjutant.Tests.Security;

/// <summary>
/// Roles in the user store: the one-time upgrade that keeps every existing administrator an
/// instance administrator, the default role of later additions, and the disable flag.
/// </summary>
[TestClass]
public class UserRoleTests
{
    private string _directory = "";
    private string _file = "";

    [TestInitialize]
    public void CreateTempDirectory()
    {
        _directory = Path.Combine(Path.GetTempPath(), "adjutant-roles-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _file = Path.Combine(_directory, "admin-users.json");
    }

    [TestCleanup]
    public void RemoveTempDirectory()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private AdminUserStore CreateStore() => new(NullLogger<AdminUserStore>.Instance, _file);

    [TestMethod]
    public void Upgrade_MakesEveryListedAddressAnInstanceAdmin()
    {
        // A file from before roles: one user signed in, no version.
        File.WriteAllText(_file, """
            { "users": [ { "email": "signed@example.com", "provider": "google", "subject": "s1",
                           "firstSeenUtc": "2026-01-01T00:00:00Z", "lastSeenUtc": "2026-01-01T00:00:00Z" } ] }
            """);
        var store = CreateStore();

        Assert.IsTrue(store.MigrateRoles(["signed@example.com", "pending@example.com", "@domain.example"]));

        Assert.AreEqual(UserRole.InstanceAdmin, store.GetRole("signed@example.com"));
        Assert.AreEqual(UserRole.InstanceAdmin, store.GetRole("pending@example.com"),
            "a listed address that has not signed in yet was an administrator too");
        Assert.AreEqual("s1", store.Find("signed@example.com")!.Subject, "the subject binding stays");
        Assert.IsFalse(store.Find("pending@example.com")!.HasSignedIn);
        Assert.IsNull(store.Find("@domain.example"), "a domain entry gets no record of its own");
    }

    [TestMethod]
    public void Upgrade_MakesAUserLetInByADomainEntryAnInstanceAdmin()
    {
        var store = CreateStore();
        store.RecordSignIn("someone@domain.example", "google", "s1");

        store.MigrateRoles(["@domain.example"]);

        Assert.AreEqual(UserRole.InstanceAdmin, store.GetRole("someone@domain.example"));
    }

    [TestMethod]
    public void Upgrade_RunsOnce_LaterAdditionsAreMembers()
    {
        var store = CreateStore();
        Assert.IsTrue(store.MigrateRoles(["first@example.com"]));

        // A later start with a longer list: the new address must not become an administrator.
        var restarted = CreateStore();
        Assert.IsFalse(restarted.MigrateRoles(["first@example.com", "later@example.com"]));

        Assert.AreEqual(UserRole.InstanceAdmin, restarted.GetRole("first@example.com"));
        Assert.AreEqual(UserRole.Member, restarted.GetRole("later@example.com"));
    }

    [TestMethod]
    public void Upgrade_IsRecordedAlsoWhenNothingChanges()
    {
        // A domain-only allow-list where nobody signed in yet: the upgrade makes nobody an
        // administrator. The store keeps a later address a member. The sign-in processor makes
        // the first new user an instance administrator while the server has none
        // (ReachableAdminTests).
        var store = CreateStore();
        Assert.IsTrue(store.MigrateRoles([]));

        Assert.IsFalse(CreateStore().MigrateRoles(["new@example.com"]));
        Assert.AreEqual(UserRole.Member, CreateStore().GetRole("new@example.com"));
    }

    [TestMethod]
    public void ARecordBeforeTheFirstSignIn_IsWrittenWithAnEmptyProvider()
    {
        // An older version reads "provider" as a required string. An empty value means
        // "not signed in" in this version.
        CreateStore().SetRole("new@example.com", UserRole.InstanceAdmin);

        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(_file));
        var user = json.RootElement.GetProperty("users")[0];
        Assert.AreEqual("", user.GetProperty("provider").GetString());

        var reloaded = CreateStore();
        Assert.IsFalse(reloaded.Find("new@example.com")!.HasSignedIn);
        Assert.IsFalse(reloaded.HasRecordedSignIn(["google", ""]), "an empty provider is never a sign-in");
    }

    [TestMethod]
    public void AnEmptyProviderInTheFile_MeansNotSignedIn()
    {
        File.WriteAllText(_file, """
            { "version": 2, "users": [ { "email": "a@example.com", "provider": "", "role": "InstanceAdmin",
                                         "firstSeenUtc": "2026-01-01T00:00:00Z", "lastSeenUtc": "2026-01-01T00:00:00Z" } ] }
            """);

        var user = CreateStore().Find("a@example.com")!;
        Assert.IsFalse(user.HasSignedIn);
        Assert.IsFalse(new AdminAuthConfiguration { AllowedEmails = ["a@example.com"] }
            .HasReachableInstanceAdmin([user], providerSchemes: [""]));
    }

    [TestMethod]
    public void SetRoleAndSetEnabled_PersistAndCreateARecordBeforeTheFirstSignIn()
    {
        var store = CreateStore();
        store.SetRole("new@example.com", UserRole.InstanceAdmin);
        store.SetEnabled("other@example.com", false);

        var reloaded = CreateStore();
        Assert.IsTrue(reloaded.IsInstanceAdmin("new@example.com"));
        Assert.IsFalse(reloaded.IsEnabled("other@example.com"));
        Assert.IsFalse(reloaded.Find("new@example.com")!.HasSignedIn);

        // The first sign-in of a pre-provisioned address keeps its role and binds the subject.
        Assert.AreEqual(AdminSignInResult.FirstSignIn, reloaded.RecordSignIn("new@example.com", "google", "s1"));
        Assert.AreEqual(UserRole.InstanceAdmin, reloaded.GetRole("new@example.com"));
        Assert.AreEqual(AdminSignInResult.Recognized, reloaded.RecordSignIn("new@example.com", "google", "s1"));
    }

    [TestMethod]
    public void IsInstanceAdmin_IsFalseForADisabledAdmin()
    {
        var store = CreateStore();
        store.SetRole("admin@example.com", UserRole.InstanceAdmin);
        store.SetEnabled("admin@example.com", false);

        Assert.IsFalse(store.IsInstanceAdmin("admin@example.com"));
    }

    [TestMethod]
    public void TheReservedOrganizationAdminRole_ActsAsAMember()
    {
        var store = CreateStore();
        store.SetRole("org@example.com", UserRole.OrganizationAdmin);

        Assert.AreEqual(UserRole.Member, store.GetRole("org@example.com"));
        Assert.IsFalse(store.IsInstanceAdmin("org@example.com"));
    }

    [TestMethod]
    public void ClaimingTheServer_MakesTheClaimantAnInstanceAdmin()
    {
        // What ClaimServer.razor does after the claim code is accepted.
        var store = CreateStore();
        store.MigrateRoles([]);
        store.RecordSignIn("claimant@example.com", "google", "s1");
        store.SetRole("claimant@example.com", UserRole.InstanceAdmin);

        Assert.IsTrue(CreateStore().IsInstanceAdmin("claimant@example.com"));
    }

    [TestMethod]
    public void ATokenSession_IsAlwaysTheInstanceAdmin()
    {
        var store = CreateStore();
        var token = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(AdminOidc.ProviderClaimType, AdminSessionPolicy.TokenProvider)], "cookie"));

        Assert.AreEqual(UserRole.InstanceAdmin, AdminSessionPolicy.CurrentRole(token, store));
        var access = new ConsoleAccess(store, new Helpers.TestOptionsMonitor<AdminAuthConfiguration>(new()), null!);
        Assert.AreSame(ConsoleActor.TokenAdmin, access.Resolve(token));
    }
}
