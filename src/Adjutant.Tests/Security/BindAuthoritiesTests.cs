using Adjutant.Core.Configuration;
using Adjutant.Core.Security;
using Adjutant.HttpServer.BlazorAdmin;
using Microsoft.Extensions.Logging.Abstractions;

namespace Adjutant.Tests.Security;

/// <summary>
/// The one-time upgrade that binds the users from before the authority check (#159). Without it,
/// each of them takes the authority of their next sign-in, so an instance administrator could point
/// the provider at an issuer that they control first, and sign in as that user.
/// </summary>
[TestClass]
public class BindAuthoritiesTests
{
    private const string Google = "https://accounts.google.com";
    private const string Rogue = "https://rogue.example";

    private string _directory = "";
    private string _file = "";

    [TestInitialize]
    public void CreateTempDirectory()
    {
        _directory = Path.Combine(Path.GetTempPath(), "adjutant-bind-authorities-tests", Guid.NewGuid().ToString("N"));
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

    private static AdminAuthConfiguration Config(string googleAuthority = Google, string? secret = "secret")
    {
        var config = new AdminAuthConfiguration { AllowedEmails = ["@example.com"] };
        config.Providers["google"] = new AdminAuthProviderConfiguration
        {
            Authority = googleAuthority,
            ClientId = "id",
            ClientSecret = secret
        };
        return config;
    }

    /// <summary>What the server does at startup, with a store that is read again from the file.</summary>
    private AdminUserStore Start(AdminAuthConfiguration config)
    {
        var store = CreateStore();
        AdminAuthStartup.UpgradeUserStore(store, config, NullLogger.Instance);
        return store;
    }

    /// <summary>A store of a version with roles: one user without an authority, one with, one not signed in.</summary>
    private void WriteStoreFromBeforeTheUpgrade() => File.WriteAllText(_file, """
        { "version": 2, "users": [
          { "email": "old@example.com", "provider": "google", "subject": "old",
            "firstSeenUtc": "2026-01-01T00:00:00Z", "lastSeenUtc": "2026-01-01T00:00:00Z" },
          { "email": "bound@example.com", "provider": "google", "subject": "bound", "authority": "https://other.example",
            "firstSeenUtc": "2026-01-01T00:00:00Z", "lastSeenUtc": "2026-01-01T00:00:00Z" },
          { "email": "gone@example.com", "provider": "microsoft", "subject": "gone",
            "firstSeenUtc": "2026-01-01T00:00:00Z", "lastSeenUtc": "2026-01-01T00:00:00Z" },
          { "email": "new@example.com", "provider": "",
            "firstSeenUtc": "2026-01-01T00:00:00Z", "lastSeenUtc": "2026-01-01T00:00:00Z" }
        ] }
        """);

    [TestMethod]
    public void AUserWithoutAnAuthority_IsBoundToTheCurrentOne_Normalized()
    {
        WriteStoreFromBeforeTheUpgrade();

        Start(Config(" HTTPS://Accounts.Google.com/ "));

        Assert.AreEqual(Google, CreateStore().Find("old@example.com")!.Authority);
    }

    [TestMethod]
    public void OtherRecords_StayAsTheyAre()
    {
        WriteStoreFromBeforeTheUpgrade();

        var store = Start(Config());

        Assert.AreEqual("https://other.example", store.Find("bound@example.com")!.Authority, "already bound");
        Assert.IsNull(store.Find("gone@example.com")!.Authority, "the provider is not configured");
        Assert.IsNull(store.Find("new@example.com")!.Authority, "has not signed in");
    }

    [TestMethod]
    public void AnIncompleteProvider_BindsNobody()
    {
        WriteStoreFromBeforeTheUpgrade();

        Assert.IsNull(Start(Config(secret: null)).Find("old@example.com")!.Authority);
    }

    [TestMethod]
    public void ASignInThroughAChangedAuthority_IsRefusedAfterTheUpgrade()
    {
        WriteStoreFromBeforeTheUpgrade();
        Start(Config());

        // The provider now points at another issuer, which asserts the email and the subject.
        var restarted = Start(Config(Rogue));

        Assert.AreEqual(AdminSignInResult.AuthorityMismatch,
            restarted.RecordSignIn("old@example.com", "google", "old", Rogue));
        Assert.AreEqual(AdminSignInResult.Recognized,
            restarted.RecordSignIn("old@example.com", "google", "old", Google));
    }

    [TestMethod]
    public void TheUpgrade_RunsOnce()
    {
        WriteStoreFromBeforeTheUpgrade();
        Start(Config());

        // The host's owner clears a binding to let the user in after a move, and the provider of
        // the other user is configured later. Neither is taken as the binding at a start.
        File.WriteAllText(_file, File.ReadAllText(_file).Replace($"\"authority\": \"{Google}\",", ""));
        var config = Config(Rogue);
        config.Providers["microsoft"] = config.Providers["google"];
        var restarted = Start(config);

        Assert.IsNull(restarted.Find("old@example.com")!.Authority);
        Assert.IsNull(restarted.Find("gone@example.com")!.Authority);
    }

    [TestMethod]
    public void TheUpgrade_IsRecordedAlsoWhenThereAreNoUsers()
    {
        Assert.IsTrue(MigratedStore().BindAuthorities(_ => Google));
        Assert.IsFalse(CreateStore().BindAuthorities(_ => Google));
    }

    [TestMethod]
    public void AStoreFromBeforeRoles_GetsBothUpgradesInOneStart()
    {
        File.WriteAllText(_file, """
            { "users": [ { "email": "old@example.com", "provider": "google", "subject": "old",
                           "firstSeenUtc": "2026-01-01T00:00:00Z", "lastSeenUtc": "2026-01-01T00:00:00Z" } ] }
            """);

        var store = Start(Config());

        Assert.AreEqual(UserRole.InstanceAdmin, store.GetRole("old@example.com"));
        Assert.AreEqual(Google, store.Find("old@example.com")!.Authority);
    }

    [TestMethod]
    public void BeforeTheRolesUpgrade_ItThrows_InsteadOfSkippingThatUpgrade()
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => { CreateStore().BindAuthorities(_ => Google); });
    }

    [TestMethod]
    public void AfterADowngradeThatDroppedTheAuthorities_ItRunsAgain()
    {
        WriteStoreFromBeforeTheUpgrade();
        Start(Config());

        // A build from before roles writes no version and no authority. The roles file stays.
        File.WriteAllText(_file, """
            { "users": [ { "email": "old@example.com", "provider": "google", "subject": "old",
                           "firstSeenUtc": "2026-01-01T00:00:00Z", "lastSeenUtc": "2026-01-01T00:00:00Z" } ] }
            """);
        var store = Start(Config());

        Assert.AreEqual(Google, store.Find("old@example.com")!.Authority);
        Assert.AreEqual(UserRole.Member, store.GetRole("old@example.com"), "the roles are restored, not upgraded again");
    }

    private AdminUserStore MigratedStore()
    {
        var store = CreateStore();
        store.MigrateRoles([]);
        return store;
    }
}
